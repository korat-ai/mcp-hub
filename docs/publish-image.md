# Publish the reviewed Linux image

A repository maintainer can publish a reviewed `main` revision of `korat-ai/mcp-hub` to GHCR. The release record identifies the image by its immutable OCI digest and records the full Git commit. The release workflow must already exist at `.github/workflows/publish-image.yml` on the default branch. The organization must allow GitHub-hosted runners, the pinned official actions, GHCR writes from this repository, OIDC and artifact attestations. An existing package may need to grant the repository Actions access. Newly created packages are private by default. [Manual dispatch](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch) · [GHCR access](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)

1. Review the full commit on `main`, including the Dockerfile, workflow and project changes. In Actions, open **Publish reviewed image**, select **Run workflow** on **main**, enter that exact 40-character lowercase commit and type `PUBLISH`. The CLI equivalent uses the SHA from that review.

   ```sh
   gh workflow run publish-image.yml --repo korat-ai/mcp-hub --ref main \
     -f reviewed_sha="$REVIEWED_SHA" -f confirm=PUBLISH
   ```

2. Wait for the product tests and image checks to succeed. They run on separate GitHub-hosted runners from the same commit. The product job uses the SDK from `global.json` and Node 24. It runs the catalog, sharing and SSO tests, PostgreSQL persistence tests and the frontend suite with four workers. The Auth and Persistence projects each use their own temporary PostgreSQL 16 cluster over a private Unix socket. Every selected .NET class must appear in the TRX report, and every reported case must pass. The build uses the repository Dockerfile and checks Linux/amd64, the entry point, the revision, the backend DLL and the SPA index. A network-isolated invocation of `dotnet --list-runtimes` checks the installed ASP.NET Core patch against the Dockerfile pin. A fresh publisher retrieves the exact build artifact, verifies its archive checksum and OCI manifest digest, and rechecks the current `main` head immediately before the push. The publisher verifies the served manifest by digest, signs its provenance and verifies the generated bundle. It then [fetches the signature from GHCR](https://cli.github.com/manual/gh_attestation_verify) using `--bundle-from-oci`. At least one verified statement must identify this workflow run and attempt and include the image name and digest together in the same subject. The publisher records success only after both checks pass. [OCI image export](https://docs.docker.com/build/exporters/oci-docker/) · [Artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)

3. Download `release-record-<run>-<attempt>` from the successful run. Its `release.json` contains the immutable image reference, source SHA, archive checksum, run URL and attestation URL. Keep the accompanying provenance bundle with the record. A downstream publisher with GHCR read access can verify it against the independently reviewed SHA before promoting those exact bytes.

   ```sh
   set -eu
   test "$(jq -er .source_sha release.json)" = "$REVIEWED_SHA"
   image=$(jq -er '.image | strings | select(test("^ghcr\\.io/korat-ai/mcp-hub@sha256:[0-9a-f]{64}$"))' release.json)
   gh attestation verify "oci://$image" --repo korat-ai/mcp-hub \
     --bundle provenance.jsonl --source-ref refs/heads/main --source-digest "$REVIEWED_SHA" \
     --signer-workflow korat-ai/mcp-hub/.github/workflows/publish-image.yml --deny-self-hosted-runners
   ```

   Use `release.json.image` for promotion. Registry tags can be reassigned. The workflow creates a unique tag per commit, run and attempt for discovery.

## Recovery and coverage

If `main` advances during a build, review the new head and start a fresh dispatch. GitHub and GHCR update independently. A commit can land after the last head check. The published digest always refers to the explicitly reviewed source of that run. Promotion systems that require the current head must also check it when accepting a release.

An image can exist in GHCR when signing, verification or recording fails. Require the successful release record for promotion. Check the registry signature and package read access if the readback fails. After resolving the failure, run all jobs again while the reviewed SHA is current so the build, tests, publication and signature refer to the same attempt. A fresh dispatch or a full rebuild can produce different bytes because upstream image tags, package repositories and frontend build timestamps can change.

A successful read by the publisher establishes image contents and provenance. Each deployment repository must separately confirm its own read access to the package. A deployment and a running service health check require the consuming environment. GitHub's run and artifact retention policies govern availability of the downloadable records.

For local validation run `actionlint .github/workflows/publish-image.yml` and `python3 tests/release/test_publish_image.py -v` with Bash, jq, sha256sum and PyYAML available. The tests exercise the Bash image and publishing steps using real jq and checksums, fake registry, GitHub CLI and Docker commands, and synthetic TRX reports. A hosted run exercises the real Dockerfile, registry and signing services.
