# Security policy

## Supported versions

Security fixes go into the **latest release** of the `Metriquee.NetCore` package only. Update to it
before reporting, and update when a fix is published.

| Version | Supported |
|---|---|
| Latest release on [nuget.org](https://www.nuget.org/packages/Metriquee.NetCore) | Yes |
| Older releases and prereleases | No |

## Reporting a vulnerability

**Do not open a public issue, discussion or pull request for a vulnerability.**

Report it privately through GitHub: open the repository's **Security** tab and choose
**Report a vulnerability** ([direct link](https://github.com/metriquee/metriquee-netcore/security/advisories/new)).
Only the maintainers see the report.

Please include the package version, the .NET version, steps to reproduce or a proof of concept, and the
impact as you see it. Examples of what we treat as security issues: a secret, password or other masked
value that reaches the platform or the console unmasked; a request body read past its limits; the
ingest key leaking into logs or telemetry.

## What happens next

- We confirm we received the report within **3 working days**.
- We tell you whether we accept it, and our plan, within **10 working days**.
- We fix accepted issues in a new package release and publish a GitHub security advisory with it. We
  credit you in the advisory unless you ask us not to.
- Please keep the issue private until the advisory is published. If a fix takes longer than 90 days,
  we agree a disclosure date with you.

The self-hosted platform has its own policy:
[metriquee-self-hosted](https://github.com/metriquee/metriquee-self-hosted/security/policy).
