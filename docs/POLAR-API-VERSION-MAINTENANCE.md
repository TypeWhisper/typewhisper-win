# Polar license API maintenance

Tracking: [issue #471](https://github.com/TypeWhisper/typewhisper-win/issues/471).

## Contract and evidence (2026-12-03)

`LicenseService` pins activation, validation, deactivation, and activation rollback
requests to `Polar-Version: 2026-10`. Builds 1.1.0 through 1.2.2 pinned `2026-04`.
The header belongs to each request, not the shared `HttpClient`. There is no retry
against unversioned Current.
The dedicated WinUI license clients disable automatic redirects so
license keys and activation IDs cannot be forwarded to a redirected origin.
Redirect responses fail the operation and retain stored license state.

The [versioning documentation](https://polar.sh/docs/api-reference/versioning)
states that Polar releases a new version in the first week of January, April, July,
and October. At each release Next becomes Current, Current becomes Deprecated, and
Deprecated is removed. Omitted headers follow Current, and malformed, unknown, or
removed versions return 404. Responses identify the contract in `Polar-Version`.
As of 2026-12-03, `2026-10` is Current, `2026-04` is Deprecated and will be removed
with the January 2027 release, and `2027-01` is Next. `2026-10` becomes Deprecated in
January 2027 and is removed with the April 2027 release.

Public probes against `api.polar.sh` on 2026-12-03 used an invented key and invented
UUIDv4 organization and activation IDs. No real license or account credentials were
used, and nothing was activated. Observations:

| Request | HTTP | Response header | Response body |
| --- | --- | --- | --- |
| Validate or deactivate with `2026-10` | 404 | `Polar-Version: 2026-10` | `{"error":"ResourceNotFound","detail":"Not found"}` |
| Validate or deactivate with `2026-04` | 404 | `Polar-Version: 2026-04` | `{"error":"ResourceNotFound","detail":"Not found"}` |
| Validate with `2027-01` | 404 | `Polar-Version: 2027-01` | `{"error":"ResourceNotFound","detail":"Not found"}` |
| Validate or deactivate with `1900-01` | 404 | No `Polar-Version` | `{"detail":"Not Found"}` |
| Validate without the header | 404 | `Polar-Version: 2026-10` | `{"error":"ResourceNotFound","detail":"Not found"}` |

### Differences between `2026-04` and `2026-10`

Compared using the [API changelog](https://polar.sh/docs/changelog/api) and the
versioned references of
[activate](https://polar.sh/docs/api-reference/2026-10/customer_portal/activate-license-key),
[validate](https://polar.sh/docs/api-reference/2026-10/customer_portal/validate-license-key), and
[deactivate](https://polar.sh/docs/api-reference/2026-10/customer_portal/deactivate-license-key)
(replace `2026-10` with `2026-04` in the links for the older pages).

- Request bodies are identical. Activation takes `key`, `organization_id`, `label`,
  `conditions`, and `meta`; validation takes `key`, `organization_id`, and optional
  `activation_id`, `benefit_id`, `customer_id`, `increment_usage`, and `conditions`;
  deactivation takes `key`, `organization_id`, and `activation_id`.
- License key responses from activation and validation gain `member_id` and `member`,
  which identify the seat member holding the key and are `null` for keys granted
  directly to a customer. The client ignores both.
- `id`, `status` (always `granted` on success), `expires_at`, `benefit_id`,
  `limit_activations`, `usage`, `validations`, and the validation response's
  `activation` are unchanged.
- Error responses are unchanged: `{"error":"ResourceNotFound","detail":...}` for 404,
  `NotPermitted` for a revoked, disabled, expired, or exhausted key on activation,
  `BadRequest` for an exceeded usage increment on validation, and the usual 422
  validation error.

For the next migration, the `2027-01` changelog removes `user_id` and `user` from
license keys (unused here), rejects `null` for non-nullable request fields, and
returns 403 when reactivating a key whose grant was revoked manually.

### Error handling

Polar's [license service source at the inspected revision](https://github.com/polarsource/polar/blob/7115a0d76944a4b256bada1c52f33a9727f6d3c0/server/polar/license_key/service.py)
also raises `ResourceNotFound` for a missing activation, revoked/inactive license,
or expired license. The client requires HTTP 404, the exact structured `error`
value, and the matching response version before clearing local state. A bare 404,
generic missing-resource text, legacy `type` alone, or an absent/mismatched version
preserves credentials, entitlement, and the last successful validation timestamp.
Unknown 404s expose an update/contact-support message. Existing validation
intervals (commercial: 7 days; supporter: 30 days) and offline behavior are
unchanged. Network failures do not advance validation timestamps or erase licenses.

## Local verification

```powershell
dotnet test tests/TypeWhisper.Platform.Tests/TypeWhisper.Platform.Tests.csproj --filter FullyQualifiedName~LicenseServiceTests
F:\typewhisper\typewhisper-dev-tools\build-typewhisper-windows-dev.ps1 --run <current-checkout-or-worktree>
```

The tests simulate both entitlement types, all license operations, isolated request
headers, unsupported/ambiguous responses, persistence across restart, confirmed
missing/revoked/expired licenses, inactive validation results, offline retries, and
response bodies in the pinned version's shape. They do not require a Polar account
and do not send network requests.

The license tests now live in the platform test project and run in Windows PR CI.
WinUI owns `src/TypeWhisper.WinUI/Platform/LicenseService.cs` and embeds the English
license strings, including the compatibility error; `WinUILicensing` forwards
service errors to its license notice. No separate copy of the API integration
needs updating. Native builds and launches use the supported development script
and its published WinUI output. Tests do not perform live license activation.

## Release and migration follow-up

Proposed accountable owner: Marco / TypeWhisper Windows release maintainer.
The dates below are planning targets, not scheduled jobs or completed releases.

| Target date | Work | Status |
| --- | --- | --- |
| 2026-09-28 | Ship the `2026-04` pin and credential-preservation fix through direct/Velopack and Microsoft Store channels. | Shipped in 1.1.0 (2026-10-14) |
| 2026-11-16 | Provision a dedicated sandbox license and run activation → validation → deactivation for commercial and supporter entitlements. | Not done; the `2026-10` move relies on the reference comparison and public probes above |
| December 2026 | Ship the `2026-10` pin in Daily builds from `main`. Stable 1.2.x keeps `2026-04`; no backport to `release/1.2` (decided 2026-12-03 and again 2026-12-08). Stable gets the pin with 1.3.0, which has to be published before Polar's January 2027 release. | In Daily builds since #840; 1.3.0-rc.1 next |
| Mid-March 2027 | After Polar's January 2027 release, move to `2027-01` and ship before `2026-10` is removed in the first week of April 2027. | Planned |

For the real lifecycle check, use a sandbox-only organization/key, a unique device
label, and delete that test activation afterward. Record date, app revision, HTTP
statuses and returned versions; never log license keys or request bodies. Exercise
both an unsupported version and a missing activation, then reload the local
credential store to verify the different outcomes.

## Older installations

Builds 1.0.9 and earlier send unversioned requests and follow Current. They treat
every 404 as a missing license and erase saved state, so they depend on Current
keeping a compatible contract for these endpoints.

Builds 1.1.0 through 1.2.2 send `2026-04`. Once Polar removes it, every license
request returns a bare 404 without `Polar-Version`. These builds keep keys,
activation IDs, and the last successful check:

- A license stays active until its offline allowance runs out: 37 days after the last
  successful check for a commercial license and 60 days for a supporter license.
  Checks run at startup when due and fail silently in the meantime; Refresh status
  shows the compatibility error asking the user to update.
- After that the license shows as expired with the message that TypeWhisper could not
  reach the licensing service, and commercial features stop working.
- Activating a new key, deactivating, or applying a managed key fails with the
  compatibility error.
- Updating to a build with a supported pin restores the license at the next check.

The same applies to builds pinned to `2026-10` once Polar removes it in April 2027.
Publish an update notice with each migration, verify direct updater and Store
delivery, and retain a recovery path for users who skip releases. Never silently
redirect old clients to an untested Current contract. Review this plan ahead of
every quarterly Polar release and record the next owner, migration target, sandbox
evidence, and minimum fixed app versions in the tracking issue.
