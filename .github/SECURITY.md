# Security policy

Thank you for helping keep Kaption and its players safe.

## Report a problem privately

Use GitHub's private reporting: **[Report a vulnerability](https://github.com/wojciechowskiapp/Kaption/security/advisories/new)** (the Security tab, then "Report a vulnerability"). Only the maintainers can see your report.

If you can't use GitHub, [kaption.one/contact](https://kaption.one/contact/) lists our security address.

Please don't post anything that could be exploited in a public issue, a pull request or on Discord.

A good report says:

- what is affected: the Windows app in this repository, the website kaption.one, or its server (api.kaption.one);
- the Kaption version (the bottom-left corner of Kaption's window);
- how to see the problem, and what an attacker could do with it.

Text, screenshots and short videos are all fine.

## What happens next

- We read every report. There is no fixed reply time.
- We work with you on a fix and agree with you when to talk about it in public.
- If you'd like credit, we name you, or your handle, in the release notes of the fix. If you'd rather stay anonymous, that's fine too.

## Scope

In scope: the desktop app in this repository, kaption.one, api.kaption.one, the encrypted subtitle files the app downloads, and how Kaption prepares and delivers them.

Out of scope: problems in third-party libraries (please report those to their projects as well), social engineering, denial of service by flooding our servers, reports from automated scanners without a working example, and missing security headers on plain pages (a normal issue is fine for those).

## Testing in good faith

If you follow this policy in good faith, we won't take legal action against you, and we'll work with you on disclosure. It's fine to:

- reverse-engineer the released Kaption app to check a suspected problem;
- read and build the source code in this repository;
- create test accounts to try device limits or several devices at once (tell us which ones, so we can delete them).

Please don't access or keep other people's data, don't disrupt the service for players (test only against your own accounts), and don't run mass automated scans against our servers.

## What is public about our protections

These are not secrets. Knowing them helps you send a report we can act on.

- **Sign-in:** the website keeps your session in an HttpOnly cookie. Each device gets its own token, and you can remove a device from your account page.
- **Access checks** run on the server. The checks inside the app are only there to make the app easier to use, and nothing relies on them.
- **Subtitle files** (`.gisub`) are encrypted with keys made for your PC: AES-256-CBC with HMAC-SHA256 (encrypt-then-MAC) for packs, and AES-256-CTR with an HMAC-SHA256 per 4 KB block for the matcher file. The per-device secret comes from the server and is stored with Windows DPAPI. There is no secret key in this source code. If you can decrypt a current file you recorded on your own PC, that is in scope.
- **Key stretching:** PBKDF2-SHA256, 100,000 iterations by default.
- **Crash reports** are off unless you switch them on. The public source has no reporting address built in. The released app has one, and it can only send reports, not read them.

A wrong mode, a reused IV, a weak salt or a comparison that leaks timing in any of these is in scope.

---

*Last updated: 2026-12-08.*
