# Contributing

Thanks for helping. This file is short on purpose.

## Before you start

- **Bugs and ideas:** open an issue first for anything bigger than a small fix, so we can agree on the
  approach before you spend time on it.
- **Security problems:** never in a public issue. See [SECURITY.md](SECURITY.md).

The SDK is licensed under [Apache-2.0](LICENSE); by opening a pull request you agree that your
contribution is licensed the same way (section 5 of the license).

## Development

The SDK targets **.NET 10** only. [CLAUDE.md](CLAUDE.md) describes the architecture: the middleware, the
sender, console logs, log forwarding and tracing.

```bash
dotnet build Metriquee.sln
dotnet test Metriquee.sln
```

To try a change in a real app, pack it locally and reference `0.0.0-local` (the
[sample API](https://github.com/metriquee/metriquee-sample) does this with `pack-local.ps1`):

```bash
dotnet pack Metriquee.NetCore/Metriquee.NetCore.csproj -c Release -p:Version=0.0.0-local -o ./artifacts
```

## Pull requests

- CI (`.github/workflows/ci.yml`: build, tests, test pack) must be green.
- One topic per pull request, with a short description of what changes and why.
- Add or update tests for behaviour you change, and the [README](README.md) when an option, a default or
  a behaviour changes.
- Keep the public API small: models and services are `internal sealed`; only options, the two extension
  methods, `IMetriquee` and the health check API are public.
- Nothing sensitive may leave the app unmasked: new captured data goes through the existing masking.

## Releases and changelog

Releases are published by CI from a `v*` tag ([RELEASE.MD](RELEASE.MD)). There is no `CHANGELOG` file:
each GitHub release gets notes generated from the merged pull requests, so a clear pull request title
is the changelog entry.
