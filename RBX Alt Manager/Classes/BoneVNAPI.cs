using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Client for the bonevn.net developer API (https://api.bonevn.net).
    /// Currently implements the <c>getcookie</c> service: submit user:pass lines,
    /// poll the order, and download the returned .ROBLOSECURITY cookies.
    /// </summary>
    public static class BoneVNAPI
    {
        private static readonly RestClient Client = new RestClient(new RestClientOptions("https://api.bonevn.net")
        {
            ThrowOnAnyError = false,
            MaxTimeout = 60000
        });

        /// <summary>API key, read from the [BoneVN] ApiKey setting. Set via the Settings UI / ini file.</summary>
        public static string ApiKey =>
            AccountManager.IniSettings.Section("BoneVN") is var S && S.Exists("ApiKey") ? S.Get<string>("ApiKey") : string.Empty;

        public static bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

        #region Result types

        public class OrderResult
        {
            public bool Ok;
            /// <summary>Error code from the API (see docs), or a local code like "no_api_key" / "request_failed".</summary>
            public string Error;
            public string Message;
            public string OrderId;

            /// <summary>Per-account cookies, keyed by the username returned by the API. Only successful rows.</summary>
            public Dictionary<string, string> Cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Usernames that failed, keyed to the granular result_type (e.g. "banned").</summary>
            public Dictionary<string, string> Failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Usernames dropped before billing, keyed to the skip bucket (cooldown / ownership / ...).</summary>
            public Dictionary<string, string> Skipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        /// <summary>
        /// Runs the getcookie service for the given accounts and returns the cookies.
        /// Accounts must be "user:pass" (or "user:pass:cookie"). Blocks until the order finishes or times out.
        /// </summary>
        /// <param name="accounts">Lines in user:pass form.</param>
        /// <param name="progress">Optional status callback (e.g. to update a label).</param>
        /// <param name="timeout">Overall wait for the order to finish.</param>
        public static async Task<OrderResult> GetCookies(IEnumerable<string> accounts, Action<string> progress = null, TimeSpan? timeout = null, CancellationToken token = default)
        {
            var Result = new OrderResult();

            if (!HasKey)
            {
                Result.Error = "no_api_key";
                Result.Message = "No BoneVN API key set. Add [BoneVN] ApiKey to your settings.";
                return Result;
            }

            var Accounts = accounts?.Select(a => a?.Trim()).Where(a => !string.IsNullOrEmpty(a)).ToList() ?? new List<string>();

            if (Accounts.Count == 0)
            {
                Result.Error = "no_accounts";
                Result.Message = "No accounts provided.";
                return Result;
            }

            void Report(string s) { try { progress?.Invoke(s); } catch { } }

            // --- Submit -------------------------------------------------------
            Report($"Submitting {Accounts.Count} account(s)...");

            var SubmitRequest = new RestRequest("/v1/orders", Method.Post)
                .AddHeader("X-API-Key", ApiKey)
                .AddHeader("Idempotency-Key", Guid.NewGuid().ToString())
                .AddJsonBody(new { service = "getcookie", accounts = Accounts });

            var SubmitResponse = await Client.ExecuteAsync(SubmitRequest, token);

            if (!TryParse(SubmitResponse, out JObject SubmitJson))
            {
                Result.Error = "request_failed";
                Result.Message = $"Submit failed ({(int)SubmitResponse.StatusCode}): {SubmitResponse.ErrorMessage ?? SubmitResponse.Content}";
                return Result;
            }

            if (SubmitJson.Value<bool?>("ok") != true)
            {
                Result.Error = SubmitJson.Value<string>("error") ?? "unknown_error";
                Result.Message = SubmitJson.Value<string>("message") ?? SubmitResponse.Content;
                Result.OrderId = SubmitJson.Value<string>("order_id"); // present on some 5xx for reconciliation
                return Result;
            }

            Result.OrderId = SubmitJson.Value<string>("order_id");

            if (SubmitJson["skipped"] is JObject Skipped)
                foreach (var Bucket in Skipped)
                    if (Bucket.Value is JArray Names)
                        foreach (var Name in Names.Select(n => n.Value<string>()).Where(n => !string.IsNullOrEmpty(n)))
                            Result.Skipped[Name] = Bucket.Key;

            if (string.IsNullOrEmpty(Result.OrderId))
            {
                Result.Error = "no_order_id";
                Result.Message = "Submit succeeded but no order_id was returned.";
                return Result;
            }

            // --- Poll ---------------------------------------------------------
            var Deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(10));
            string Status = "pending";

            while (DateTime.UtcNow < Deadline)
            {
                token.ThrowIfCancellationRequested();

                await Task.Delay(3000, token);

                var StatusRequest = new RestRequest($"/v1/orders/{Result.OrderId}", Method.Get).AddHeader("X-API-Key", ApiKey);
                var StatusResponse = await Client.ExecuteAsync(StatusRequest, token);

                if (!TryParse(StatusResponse, out JObject StatusJson) || !(StatusJson["order"] is JObject Order))
                    continue; // read endpoints are safe to retry

                Status = Order.Value<string>("status") ?? Status;

                int Processed = Order.Value<int?>("processed") ?? 0;
                int Total = Order.Value<int?>("total") ?? Accounts.Count;
                Report($"Order {Status}: {Processed}/{Total}");

                if (Status == "completed" || Status == "failed") break;
            }

            if (Status != "completed" && Status != "failed")
            {
                Result.Error = "timeout";
                Result.Message = $"Order {Result.OrderId} did not finish in time (last status: {Status}).";
                return Result;
            }

            // --- Results ------------------------------------------------------
            Report("Downloading results...");

            var ResultsRequest = new RestRequest($"/v1/orders/{Result.OrderId}/results", Method.Get).AddHeader("X-API-Key", ApiKey);
            var ResultsResponse = await Client.ExecuteAsync(ResultsRequest, token);

            if (!TryParse(ResultsResponse, out JObject ResultsJson) || !(ResultsJson["items"] is JArray Items))
            {
                Result.Error = "results_failed";
                Result.Message = $"Could not download results for {Result.OrderId}.";
                return Result;
            }

            foreach (var Item in Items.OfType<JObject>())
            {
                string Account = Item.Value<string>("account");
                string Category = Item.Value<string>("category");
                string Type = Item.Value<string>("result_type");

                if (string.IsNullOrEmpty(Account)) continue;

                string Cookie = ExtractCookie(Item["results"]);

                if (!string.IsNullOrEmpty(Cookie))
                {
                    // Diagnostic (does not leak the secret part of the cookie)
                    Program.Logger.Info($"[BoneVN] {Account}: cookie len={Cookie.Length}, startsWithWarning={Cookie.StartsWith("_|WARNING")}, category={Category}");
                    Result.Cookies[Account] = Cookie;
                }
                else
                {
                    Program.Logger.Info($"[BoneVN] {Account}: no cookie (category={Category}, type={Type}, results={Truncate(Item["results"]?.ToString())})");
                    Result.Failed[Account] = Type ?? Category ?? "failed";
                }
            }

            Result.Ok = true;
            Report($"Done: {Result.Cookies.Count} cookie(s), {Result.Failed.Count} failed.");

            return Result;
        }

        /// <summary>Pulls the .ROBLOSECURITY cookie out of a result "results" token, whether it's a plain string or an object wrapping the cookie. Trims whitespace/newlines that would corrupt the cookie header.</summary>
        private static string ExtractCookie(JToken results)
        {
            if (results == null || results.Type == JTokenType.Null) return null;

            string Raw = null;

            if (results.Type == JTokenType.String)
                Raw = results.Value<string>();
            else if (results is JObject Obj)
                foreach (var Key in new[] { "cookie", "cookies", ".ROBLOSECURITY", "roblosecurity", "security_token", "securitytoken", "token", "value" })
                    if (Obj[Key]?.Type == JTokenType.String) { Raw = Obj.Value<string>(Key); break; }

            if (string.IsNullOrWhiteSpace(Raw)) return null;

            Raw = Raw.Trim();

            // If the cookie is embedded in a longer string, keep from the warning marker onward
            int Marker = Raw.IndexOf("_|WARNING", StringComparison.Ordinal);
            if (Marker > 0) Raw = Raw.Substring(Marker);

            return Raw;
        }

        private static string Truncate(string s, int max = 60)
        {
            if (string.IsNullOrEmpty(s)) return "(null)";
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        private static bool TryParse(RestResponse response, out JObject json)
        {
            json = null;

            if (response == null || string.IsNullOrEmpty(response.Content)) return false;

            try { json = JObject.Parse(response.Content); return true; }
            catch (JsonException) { return false; }
        }
    }
}
