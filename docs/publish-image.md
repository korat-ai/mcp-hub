# Publish the reviewed Linux image

A repository maintainer can publish a reviewed `main` revision of `korat-ai/mcp-hub` to GHCR. The release record identifies the image by its immutable OCI digest and records the full Git commit. The release workflow must already exist at `.github/workflows/publish-image.yml` on the default branch. The organization must allow GitHub-hosted runners, the pinned official actions, GHCR writes from this repository, OIDC and artifact attestations. An existing package may need to grant the repository Actions access. Newly created packages are private by default. [Manual dispatch](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch) · [GHCR access](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)

1. Review the full commit on `main`, including the Dockerfile, workflow and project changes. In Actions, open **Publish reviewed image**, select **Run workflow** on **main**, enter that exact 40-character lowercase commit and type `PUBLISH`. The CLI equivalent uses the SHA from that review.

   ```sh
   gh workflow run publish-image.yml --repo korat-ai/mcp-hub --ref main \
     -f reviewed_sha="$REVIEWED_SHA" -f confirm=PUBLISH
   ```

2. Wait for the product tests and image checks to succeed. They run on separate GitHub-hosted runners from the same commit. The [product checks](#product-checks) use the SDK from `global.json` and Node 24. They exercise the catalog, sharing, SSO, publisher, persistence and frontend on the same revision. The build uses the repository Dockerfile and checks Linux/amd64, the entry point, the user (a number other than 0), the revision, the backend DLL and the SPA index. An invocation of `dotnet --list-runtimes` without network and with a read-only root file system checks the installed ASP.NET Core patch against the Dockerfile pin. A fresh publisher retrieves the exact build artifact, verifies its archive checksum and OCI manifest digest, and rechecks the current `main` head immediately before the push. The publisher verifies the served manifest by digest, signs its provenance and verifies the generated bundle. It then [fetches the signature from GHCR](https://cli.github.com/manual/gh_attestation_verify) using `--bundle-from-oci`. At least one verified statement must identify this workflow run and attempt and include the image name and digest together in the same subject. The publisher records success only after both checks pass. [OCI image export](https://docs.docker.com/build/exporters/oci-docker/) · [Artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)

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

## Product checks

The [HTTP consumer PR workflow](../.github/workflows/test-http-consumer.yml)
runs two independent checks of the same revision. `product_tests` has 70 minutes
for the .NET suites. `frontend_tests` has 15 minutes to install dependencies,
build the console and run its tests. Both must pass for `http_consumer` to pass.
A slow backend run cannot use up the time reserved for the console.

[Publication](../.github/workflows/publish-image.yml) runs both sets of steps in
one 70-minute `product_tests` job after the reviewed revision passes `guard`.
The deployment check requires four successful jobs in the same attempt
(`guard`, `build`, `product_tests`, `publish`). A [workflow test](../tests/release/test_employee_workflow.py)
compares checkout, setup and test steps across the two workflows.

Before transferring the image, `build` copies the entire `/app/wwwroot/app`
directory from a stopped container into a fresh directory. The
[catalog browser test](../apps/Korat.App/tests/browser/catalog-search.mjs)
opens those packaged files in Chrome without rebuilding the frontend.
In a fresh profile it opens the catalog before sign-in, checks the work
account option against the simulated provider response and follows the
link to a local stub that expects the catalog as the return path. It also
checks search, shared service details and the access removal status. The
version dialog must show the full reviewed commit for the frontend even when
the simulated API reports a different commit. Missing entry assets, a stale
frontend or a failed browser check stop the transfer.

The browser uses local responses for sign-in and API calls. Check routing,
work sign-in and actual tool calls separately on the installed application.

Of the six .NET suites, only Auth runs in five parallel parts. Each
process has its own temporary PostgreSQL 16 cluster on a private Unix socket.
Broker tests start their own instances on test-local ports. Persistence uses a
separate PostgreSQL fixture. Every selected .NET class must appear in the TRX
and every reported case must pass.

* [Discovery](../tests/release/Discovery/Program.cs) uses the installed SDK's
  [VSTest translation layer](https://learn.microsoft.com/dotnet/core/testing/unit-testing-mstest-running-tests#programmatic-test-discovery-and-execution)
  and the project's xUnit adapter to enumerate the built Auth assembly. Recheck
  the SDK references, IDs, XML label escaping and truncation when updating either.
* [The plan](../tests/release/auth_plan.py) checks the mandatory cases first.
  Parts 0–3 split the publication web class by whole method, assigning larger
  theories first. Part 4 covers the other selected classes. A partition may
  contain repeated display names. The [runner](../tests/release/auth_parts.py)
  checks test IDs, methods and labels against discovery. It matches each unique
  execution to its definition, entry and result, then checks the combined set.
* A failed process or incomplete report stops the product check. Publication
  requires both product checks and the image build to succeed. Compare elapsed
  time in Actions with the totals for the slowest classes. Case times can overlap.
  Discovery, Auth console logs and TRX reports remain on the runner.

To reproduce the Auth check from the repository root, set `KORAT_TEST_NATS_SERVER`
to the absolute path of the test broker executable and `PG_BIN` to the PostgreSQL 16
bin directory. Use a new output directory for each run.

```sh
python3 -B tests/release/check_product_tests.py "$(mktemp -d)/product-results" \
  --partition-auth --project Korat.Auth.Tests --auth-postgres-bin "$PG_BIN"
```

## Database files in the image

Before transferring the archive, the build checks `Korat.Persistence.dll`,
`Korat.Persistence.pdb` and `Korat.Cloud.dll` from the same stopped container. The
[schema reader](../tests/release/PackagedSchema/Program.cs) compares all EF
migration IDs for `KoratDbContext` with the reviewed migration filenames
and checks the standard EF-generated context and ID declarations in the
matching designer files. Review this check if the generator format changes.
Two versions can have the same last migration and different steps in the middle.
Even an unchanged ID can hide a different migration body. The reader requires
the portable PDB associated with the persistence assembly and compares the
compiler's SHA-256 checksums with every C# file under
`src/Korat.Persistence/Migrations`, including designers and the model snapshot.
Keep the original file bytes, including line endings, when repeating this check.
The reader also compares the names and bytes of the embedded Orleans SQL
scripts with the files in `apps/Korat.Cloud/Clustering/Sql`.

To repeat the check, place all three files from the same build in a directory.
From the root of the matching checkout, run
`dotnet run --project tests/release/PackagedSchema -- "$assembly_dir" .`.
The reader inspects metadata without starting the application or connecting
to PostgreSQL. Matching checksums alone establish neither build provenance
nor the effect of applying a migration.
Check the target database and rehearse installation and recovery separately.

## Recovery and coverage

If `main` advances during a build, review the new head and start a fresh dispatch. GitHub and GHCR update independently. A commit can land after the last head check. The published digest always refers to the explicitly reviewed source of that run. Promotion systems that require the current head must also check it when accepting a release.

An image can exist in GHCR when signing, verification or recording fails. Require the successful release record for promotion. Check the registry signature and package read access if the readback fails. After resolving the failure, run all jobs again while the reviewed SHA is current so the build, tests, publication and signature refer to the same attempt. A fresh dispatch or a full rebuild can produce different bytes because upstream image tags, package repositories and frontend build timestamps can change.

A successful read by the publisher establishes image contents and provenance. Each deployment repository must separately confirm its own read access to the package. A deployment and a running service health check require the consuming environment. GitHub's run and artifact retention policies govern availability of the downloadable records.

For local validation run `actionlint .github/workflows/{test-http-consumer,publish-image}.yml` and `python3 -B -m unittest discover -s tests/release` with Bash, jq, sha256sum and PyYAML available. The tests exercise the Bash image and publishing steps using real jq and checksums, fake registry, GitHub CLI and Docker commands, and synthetic TRX reports. A hosted publication exercises the real Dockerfile, registry and signing services.
