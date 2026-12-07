# Developer API

Base URL: `https://api.bonevn.net`
Auth: send your key in the `X-API-Key` header on every request.

Services: `addmail`, `addphone` (2000₫), `ageverify` (1700₫), `backsecurity`, `bypasscookie` (50₫), `changepassword` (100₫), `faceid` (1000₫), `faceid_v2` (1000₫), `friend` (20₫), `generator` (320₫), `getcookie` (150₫), `renew`, `solvecaptcha` (1000₫), `solvecaptcha_v2` (800₫), `unlinkmail` (100₫), `unlock` (2000₫), `verifyacc` (5000₫), `verifyemail`

## Orders

### POST /v1/orders — Submit an order

Log in each account and run the service. Money is reserved now, charged on success.

**Headers**

- `X-API-Key` (required, string): Your API key (also accepts Authorization: Bearer <key>).
- `Idempotency-Key` (required, string): A unique string you generate per order (a UUID). One order = one key: re-sending the same key NEVER creates a second order. Finished order -> you get the original response back. Still running -> 409 idempotency_inflight (the order did land; keep retrying that key). A 5xx whose outcome is uncertain -> that same 5xx replays, carrying order_id so you can reconcile with GET /v1/orders/{id}. A failure that never touched money (4xx, or 503 service paused/unavailable) releases the key so you can fix the cause and retry it. Only use a FRESH key for a genuinely new order — switching keys after a 5xx is what creates a duplicate paid order.

**Body**

- `service` (required, string): Must be a live service — call GET /v1/services for the exact list + your prices. Example values: — getcookie, faceid, friend, unlock, backsecurity, changepassword, unlinkmail, bypasscookie, addmail, solvecaptcha, generator, ageverify
- `accounts` (required, string[]): One account per item, STRICT format — ':' is the only separator (no '/' or tabs); username = 3–50 letters/digits/_ or an email; the password may contain spaces (but not ':', and not at the start or end); cookie must start with _|WARNING:. Accepted shapes per service (from GET /v1/services input_formats): getcookie user:pass | user:pass:cookie · solve-captcha / bypasscookie / friend cookie | user:pass:cookie · unlock cookie | user:cookie | user:pass:cookie · faceid / ageverify / changepassword / unlinkmail user:pass:cookie · addmail user:pass:cookie[:email] · backsecurity user | user:pass | user:pass:cookie. Any bad line rejects the whole order with 422 invalid_line_format. Up to 10,000 for most services — a few cap lower (solve-captcha: 2,000). Over the cap returns 422 accounts_limit_exceeded, which names the exact limit.
- `options` (optional, object): Per-service extras (region, product_code, …). GET /v1/services returns the exact contract per service in its options field — required flags, allowed values and defaults. A key that isn't recognised is rejected with 422 unknown_option (never ignored), so a typo can't quietly run the order on a default.

**Request**

```bash
curl -X POST https://api.bonevn.net/v1/orders \
  -H "X-API-Key: BONE_xxxx.your-secret" \
  -H "Idempotency-Key: $(uuidgen)" \
  -H "Content-Type: application/json" \
  -d '{"service":"getcookie","accounts":["user1:pass1","user2:pass2"]}'
```

**Response**

```json
{
  "ok": true,
  "order_id": "getcookie_8f21c0",
  "service": "getcookie",
  "rows_created": 2,
  "reserved_amount": 400,
  "currency": "VND",
  "status": "pending",
  "skipped": { "cooldown": ["user3"], "ownership": [], "expired": [], "not_found": [], "owned_by_other": [] }
}
```

> status is pending (reserve held) or processing. Save order_id, then poll. Each skipped bucket is an ARRAY OF USERNAMES dropped before billing (cooldown / ownership / warranty) — read it, or those accounts look like they vanished. rows_created counts what was actually queued, which is len(accounts) minus everything in skipped.

### POST /v1/orders/validate — Validate a payload (dry run)

Same body as submit, no Idempotency-Key needed. Creates nothing and costs nothing — use it while wiring up your integration.

**Headers**

- `X-API-Key` (required, string): Your API key.

**Body**

- `service` (required, string): Same as submit.
- `accounts` (required, string[]): Same as submit.
- `options` (optional, object): Same as submit.

**Request**

```bash
curl -X POST https://api.bonevn.net/v1/orders/validate \
  -H "X-API-Key: BONE_xxxx.your-secret" \
  -H "Content-Type: application/json" \
  -d '{"service":"addmail","accounts":["user1:pass1"],"options":{"product_code":"BACKSEC7"}}'
```

**Response**

```json
{
  "ok": true,
  "valid": true,
  "service": "addmail",
  "accounts": 1
}
```

> Checks the PAYLOAD only — service name and options. It does NOT check balance, ownership, cooldown, service state or price, so valid: true is not a promise that submit will succeed. A bad payload returns the same 422 code submit would.

### GET /v1/orders/{id} — Order status

Poll until status is completed or failed.

**Path parameters**

- `id` (required, string): order_id returned by submit.

**Request**

```bash
curl https://api.bonevn.net/v1/orders/getcookie_8f21c0 \
  -H "X-API-Key: BONE_xxxx.your-secret"
```

**Response**

```json
{
  "ok": true,
  "order": {
    "order_id": "getcookie_8f21c0",
    "worker": "getcookie",
    "status": "completed",
    "total": 2, "processed": 2, "success": 2, "failed": 0,
    "billable_count": 2, "refunded_count": 0,
    "cost": 360, "billing_status": "settled",
    "reserved_amount": null, "charged_amount": 360,
    "source": "api",
    "created_at": "2026-09-15T10:20:00Z",
    "completed_at": "2026-09-15T10:24:30Z",
    "queue_order": null
  }
}
```

> status ∈ queued · processing · completed · failed. billing_status flips pending → settled once the final charge is computed and the unused reserve released.

### GET /v1/orders/{id}/results — Download results

Per-account results. success rows carry the deliverable in results.

**Path parameters**

- `id` (required, string): order_id.

**Query parameters**

- `category` (optional, string): Filter by bucket: success · failed · refunded.
- `result_type` (optional, string): Filter by granular type (e.g. banned).

**Request**

```bash
curl "https://api.bonevn.net/v1/orders/getcookie_8f21c0/results?category=success" \
  -H "X-API-Key: BONE_xxxx.your-secret"
```

**Response**

```json
{
  "ok": true,
  "order_id": "getcookie_8f21c0",
  "worker": "getcookie",
  "items": [
    { "account": "user1", "result_type": "success", "category": "success", "billable": true,  "results": "_|WARNING:-DO-NOT-SHARE...|_<cookie>" },
    { "account": "user2", "result_type": "banned",  "category": "failed",  "billable": false, "results": null }
  ]
}
```

> billable is the source of truth for what was charged. results is null for non-success rows.

### POST /v1/orders/{id}/cancel — Cancel pending accounts

Cancel every account no worker has picked up yet; running/finished ones continue. The reconciler refunds the cancelled rows when the order settles.

**Path parameters**

- `id` (required, string): order_id.

**Request**

```bash
curl -X POST https://api.bonevn.net/v1/orders/getcookie_8f21c0/cancel \
  -H "X-API-Key: BONE_xxxx.your-secret"
```

**Response**

```json
{
  "ok": true,
  "rows_cancelled": 2,
  "rows_still_processing": 1
}
```

> Only works while the order is active and has pending accounts — a settled/aborted order or one with nothing left to cancel returns 409.

## Catalog

### GET /v1/services — List services

Available services with YOUR effective price (catalog + per-customer overrides) and live state.

**Request**

```bash
curl https://api.bonevn.net/v1/services \
  -H "X-API-Key: BONE_xxxx.your-secret"
```

**Response**

```json
{
  "ok": true,
  "services": {
    "getcookie": { "price": 200,  "currency": "VND", "service_state": "active" },
    "faceid":    { "price": 1650, "currency": "VND", "service_state": "active" },
    "friend":    { "price": 20,   "currency": "VND", "service_state": "active" }
  }
}
```

> service_state ∈ active · paused · down. Billing is per-account — see the `billable` flag in /results (some services charge on more than just success). price is null for order-priced services.

## Account

### GET /v1/balance — Wallet balance

Your current wallet balance in VND.

**Request**

```bash
curl https://api.bonevn.net/v1/balance \
  -H "X-API-Key: BONE_xxxx.your-secret"
```

**Response**

```json
{
  "ok": true,
  "balance": 170800,
  "currency": "VND"
}
```

## Status & errors

**Order status** (poll `order.status`): queued · processing · completed · failed. `billing_status`: pending → settled.

**Result category** (per account): success (billable=true), failed (billable=false), refunded (billable=false). `result_type` is the granular reason.

**HTTP errors** — shape `{ "ok": false, "error": "<code>", "message": "…" }`:

- 400 `missing_idempotency_key` — POST /v1/orders without the Idempotency-Key header.
- 422 `invalid_line_format` — One or more accounts do not match the service's line format. Response carries invalid (index + code per bad line — never the line itself), invalid_count and accepted_formats. Nothing was charged.
- 401 `api_key_invalid` — Key missing / malformed / inactive.
- 403 `api_key_blocked` — Key blocked by ops.
- 404 `order_not_found` — Unknown order, or not yours.
- 409 `idempotency_inflight` — Same key still processing — the order DID reach us. Retry that same key (>=5s apart) until it returns the order.
- 409 `insufficient_funds` — Balance too low to hold the reserve. Nothing was charged.
- 409 `order_already_terminal` — Cancel on a settled / aborted order.
- 422 `idempotency_key_mismatch` — Same key reused with a different body.
- 422 `unknown_service` — No such service. The response lists every valid one in services.
- 422 `missing_option` — A required option is absent — response carries option + allowed.
- 422 `invalid_option` — Option value outside the allowed set — response carries allowed.
- 422 `unknown_option` — Option name not recognised (usually a typo) — response may carry did_you_mean.
- 422 `accounts_limit_exceeded` — Too many accounts in one order — response carries limit.
- 500 `internal_error` — Bug on our side. Retry freely on the READ endpoints; on POST /v1/orders the outcome is unknown — reconcile by order_id instead of switching to a new key.
- 429 `rate_limit_exceeded` — Over 1 submit / 5s — see Retry-After.
- 502 `queue_insert_uncertain` — The submit may or may not have landed and money may already be held. Carries order_id — check GET /v1/orders/{id}. Re-sending the SAME key replays this error; never switch keys.
- 502 `queue_insert_failed` — Queue insert failed and the hold was released. Carries order_id. Re-sending the same key replays this error.
- 503 `service_paused` — Service paused — API submits rejected.
- 503 `service_unavailable` — Service is down. This is the real code — there is no 'service_down'.
- 503 `api_disabled` — API kill-switch is on.
