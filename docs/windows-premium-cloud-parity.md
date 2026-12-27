# Windows Premium and cloud compatibility

## Premium overview

The Windows landing page follows `PremiumSettingsView.swift`, `PremiumFeatureOverview.swift`, and `.github/screenshots/premium*.png`: access summary, locked promotion, three tinted feature cards, and access/settings details opened on demand. Details use the existing Settings page instead of separate macOS windows. Meeting automation remains unavailable. Cloud folder sync is now connected to the Windows profile. License activation and correction learning retain their existing implementations.

## Apple account authentication

The Mac already uses a browser-based flow against `https://app.typewhisper.com` in `TypeWhisper/Services/Sync/CloudFolderSyncSettingsView.swift`:

1. Generate cryptographically random nonce and PKCE verifier. POST `nonceHash` (SHA-256 hex) and `codeChallenge` (SHA-256 base64url) to `/v1/auth/apple/web/start`.
2. Validate the returned `authorizationURL` (HTTPS, `appleid.apple.com`), `state`, and `expiresAt` before opening the system browser.
3. Accept only `typewhisper://premium-auth/callback`, match the pending state, reject errors, and require a nonempty code.
4. POST `state`, `code`, and `codeVerifier` to `/v1/auth/apple/web/exchange`.
5. Store the returned access token securely and verify the signed entitlement before granting access. The Mac verifies a pinned entitlement public key; an unverified JSON response must not grant Premium.

Related endpoints: `/v1/entitlements/current`, `/v1/entitlements/polar/device/attach`, `/v1/entitlements/polar/device/current`, and `/v1/account` (account deletion). Do not confuse local sign-out with account deletion.

Windows now implements this flow under Premium → Manage access, including protocol activation routing to the running app, cancellation and expiry handling, per-profile DPAPI token storage, pinned P256 entitlement verification, refresh, commercial license linking, and device sign-out. Account deletion is not exposed. Automated tests exercise the HTTP exchange, PKCE, signature validation, callback rejection/replay, expiry, cancellation, unauthorized sessions, and device sign-out. A real Apple login still requires user authentication in the browser; automated tests do not establish that live round trip. No Apple developer private key is included in the Windows binary.

Apple supports this web flow: https://developer.apple.com/help/account/capabilities/configure-sign-in-with-apple-for-the-web

## iCloud and folder synchronization

The Mac uses an iCloud Drive ubiquity-container file mirror (`TypeWhisperICloudBridge/PremiumICloudBridgeService.swift`), not CloudKit database records. It mirrors the container Documents folder through a macOS XPC service. That native bridge cannot be copied into Windows.

The cross-platform route is the existing `CloudFolderSyncEngine`: select a locally available cloud folder and exchange the `typewhisper-sync` package. iCloud for Windows exposes iCloud Drive through File Explorer. Whether the app-specific Mac container appears there still needs a real-device check; a shared, user-selected folder supported by both apps is the fallback. An Apple account sign-in does not itself authorize or install iCloud Drive.

Apple reference: https://support.apple.com/en-us/118443

The Windows Core already implements dictionary/snippet operations, provider detection, conflict handling, and local store adapters. The WinUI Sync & backup view and Premium sync card now share controls for folder selection, enabling/pausing sync, and manual sync. Automatic sync checks every 15 seconds, including remote-only changes. A commercial license enables folder sync without requiring Apple account sign-in. The app persists per-folder progress, serializes runs, rechecks entitlement before publication, and cancels/drains on shutdown or profile restore. Local catalogs are captured before cloud I/O and compared again before commit; concurrent changes abort publication and retry on the next tick. No profile lock is held during cloud I/O.

## Compatibility validation

Mac fixtures are checked into `tests/TypeWhisper.Core.Tests/Fixtures/PremiumSync`. Integration tests feed them through the Windows folder-sync engine in temporary directories. They cover correction import, term import, repeated-import idempotence, and legacy snippets without tags. Windows normalizes missing tags to an empty list, matching the Mac.

Dictionary and snippet IDs derive from a key that must be identical on both platforms. Windows reproduces the Mac's `folding([.caseInsensitive, .diacriticInsensitive], locale: en_US_POSIX)` in `AppleStringFolding`: full case folding (`Straße` and `STRASSE` share a key), diacritics removed only from letters below U+0510 (Latin, Greek, Cyrillic), so Japanese voiced kana, Hebrew points and Thai vowel signs stay part of the key. `normalized-keys-macos.txt` holds keys recorded on macOS 27 and is checked scalar by scalar. Windows 1.3 and older lowercased keys and removed every nonspacing mark; the engine forgets those old IDs for entries that still exist instead of deleting them, and resolves deletions that older Windows devices publish under them. Conflicts with the same timestamp compare device and operation IDs by code point, like the Mac.

Both platforms follow the same folder rules (#872, typewhisper-mac#2247):

- Times are written rounded to the nearest millisecond, halves up. RFC 3339 times with any number of fraction digits are read and cut after the third digit.
- A device removes its own operations once they are superseded and older than 90 days. A deletion that still wins stays until no other operation of its item is left. Upserts that still win stay, and so does a version-1 upsert that hides an older version-1 correction with the same folded pattern or that a remaining version-1 deletion needs to resolve its old ID. Operations held back for their date supersede nothing. Windows removes nothing in a pass that could not read every operation file. History operations are not removed.
- Operations dated more than 5 minutes ahead wait. A local item dated beyond that limit loses against any operation. A deletion that the device already carried out counts at once if it is at most 24 hours ahead and the entry is still gone there.
- Only terms carry `ctcMinSimilarity` and only corrections carry `isRegex`. A term without `ctcMinSimilarity` keeps the local value and is published once with it; `null` clears it. Values from 0 to 1 are accepted and numbers outside that range are clamped to it; the editor offers 0.4 to 0.95. At equal timestamps, a field that is present takes precedence over a missing one.
- Only a manifest of a newer package format stops the sync, and it stays untouched. A missing, broken or older manifest is replaced. Windows also stops when the file exists but cannot be opened, because it may be a newer one.
- Version-1 and version-2 operations of an unknown collection are skipped and do not block the regex migration.
- If received audio is gone from the PC, for example because a version up to 1.3.1 lost it, the next pass copies it from the sync folder again. As before, this needs audio sync and an entry created after it was turned on. Recordings made on the PC itself are not copied back.

Choosing another sync folder follows one rule on all platforms:

- The device starts with empty progress and a new device ID in the new folder and sends everything it has. This includes old History and entries received from other devices, with their dates, origins and synced audio. On Windows, `HistorySyncState.TransportDeviceId` names the folder the History progress belongs to. It is saved before the new folder, so a restart at any point is safe.
- Windows does not keep everything a Mac writes about an entry, such as the structured document. If a Mac sends the same entry to the new folder too, both files have the same date, and then the larger device ID wins on every platform. New device IDs on Windows therefore start with `00000000`, so the complete file of the Mac wins. Dates are never changed for this: an edit that kept an entry after its deletion is dated only 1 ms after it.
- Pending changes go to the previous folder first (`CloudFolderSyncRunner`), for 15 seconds at most. If that fails, the folder changes anyway and the page says so. A pass that is given up writes no more files to the previous folder and saves no more progress, even if the folder answers again later. Only an operating system call that is already running cannot be called back.
- Deletions of dictionary entries, corrections and snippets count only in the folder they were made in.
- A History deletion made on the device counts in every folder and is sent there, also after the 90 days for which the deletion list is kept. Entries that came back later are left out. Deletions by other devices count only in their folder. What automatic cleanup removed was never deleted in a folder, so it can return when the device comes back to one.
- Choosing the same folder again changes nothing.

Additional tests cover two persisted profiles, edits, deletions, restart/idempotence, concurrent local edits, cancellation, entitlement loss, malformed/missing catalogs, legacy identifiers, and acoustic `ctcMinSimilarity` preservation. These fixtures do not establish history synchronization, cloud placeholder hydration, or a live Apple-server Mac-to-Windows round trip.
