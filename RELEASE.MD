# Releasing Metriquee.NetCore

Releases are published by CI only. Nobody packs or pushes the package by hand, and no NuGet API key
exists: nuget.org trusts the `publish.yml` workflow of this repository (Trusted Publishing).

1. Make sure `main` is green and holds everything for the release.
2. Tag the commit with the version and push the tag:

   ```bash
   git tag v1.1.0
   git push origin v1.1.0
   ```

   A tag with a suffix (`v1.1.0-beta.1`) publishes a prerelease.
3. The workflow runs the tests, packs with the tag as the version
   (`dotnet pack -c Release -p:Version=1.1.0`), publishes to nuget.org and creates the GitHub release
   with the `.nupkg` attached.

The csproj has no `<Version>`: the tag is the only source of the version.

To check the package locally without publishing it:

```bash
dotnet pack Metriquee.NetCore/Metriquee.NetCore.csproj -c Release -p:Version=0.0.0-local -o ./artifacts
```
