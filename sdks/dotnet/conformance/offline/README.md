# Offline .NET SDK maintenance check

Use the repository's .NET 10 SDK and Python 3.11 or later. Verify both release bundles and their package digests before supplying the `.nupkg` files. Prepare a flat local NuGet mirror containing only the approved transitive dependencies for both versions.

Run this check from the repository root.

```sh
python3 -IB sdks/dotnet/conformance/offline/check.py \
  --previous /absolute/Korat.Publisher.0.1.0.nupkg \
  --current /absolute/Korat.Publisher.0.2.0.nupkg \
  --mirror /absolute/dependency-feed
```

The check installs 0.1.0, upgrades to 0.2.0, then restores 0.1.0 in the same temporary consumer project. Every transition uses a fresh package cache, build output and local-only source containing only the selected SDK and the supplied dependency packages. It checks resolved versions and installed archive hashes, verifies the SHA-256 of the SDK assembly loaded by the consumer, and exercises the old and new public API surfaces without starting a server or invoking MCP. The check fails if dependencies are missing or the mirror contains a publisher SDK package.

The archive and DLL checks establish correspondence with the supplied files. Signature, provenance and full MCP behavior require separate checks. No system-level cache or package configuration is modified.
