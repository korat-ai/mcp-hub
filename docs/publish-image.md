# Publish the reviewed Linux image

A repository maintainer can publish a reviewed `main` revision of `korat-ai/mcp-hub` to GHCR. The release record identifies the image by its immutable OCI digest and records the full Git commit. The release workflow must already exist at `.github/workflows/publish-image.yml` on the default branch. The organization must allow GitHub-hosted runners, the pinned official actions, GHCR writes from this repository, OIDC and artifact attestations. An existing package may need to grant the repository Actions access. Newly created packages are private by default. [Manual dispatch](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch) · [GHCR access](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)

1. Review the full commit on `main`, including the Dockerfile, workflow and project changes. In Actions, open **Publish reviewed image**, select **Run workflow** on **main**, enter that exact 40-character lowercase commit and type `PUBLISH`. The CLI equivalent uses the SHA from that review.

   ```sh
   gh workflow run publish-image.yml --repo korat-ai/mcp-hub --ref main \
     -f reviewed_sha="$REVIEWED_SHA" -f confirm=PUBLISH
   ```

2. Wait for the product tests and image checks to succeed. They run on separate GitHub-hosted runners from the same commit. The [product checks](#product-checks) use the SDK from `global.json` and Node 24. They exercise the catalog, sharing, SSO, publisher, persistence and frontend on the same revision. The build uses the repository Dockerfile and checks Linux/amd64, the entry point, the revision, the backend DLL and the SPA index. A network-isolated invocation of `dotnet --list-runtimes` checks the installed ASP.NET Core patch against the Dockerfile pin. A fresh publisher retrieves the exact build artifact, verifies its archive checksum and OCI manifest digest, and rechecks the current `main` head immediately before the push. The publisher verifies the served manifest by digest, signs its provenance and verifies the generated bundle. It then [fetches the signature from GHCR](https://cli.github.com/manual/gh_attestation_verify) using `--bundle-from-oci`. At least one verified statement must identify this workflow run and attempt and include the image name and digest together in the same subject. The publisher records success only after both checks pass. [OCI image export](https://docs.docker.com/build/exporters/oci-docker/) · [Artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)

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

The [HTTP consumer PR](../.github/workflows/test-http-consumer.yml) exercises
the full product job without publishing an image. A [workflow test](../tests/release/test_employee_workflow.py)
compares its definition with [publication](../.github/workflows/publish-image.yml).
Only publication waits for the reviewed main revision guard. The downstream
deployment check requires four successful jobs in one attempt (`guard`, `build`,
`product_tests`, `publish`). Keep all five Auth processes inside `product_tests`.

This one Linux job has 50 minutes for setup, six .NET suites, the frontend build
and the frontend suite. Only the Auth suite runs in five parallel parts. Each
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

## Recovery and coverage

If `main` advances during a build, review the new head and start a fresh dispatch. GitHub and GHCR update independently. A commit can land after the last head check. The published digest always refers to the explicitly reviewed source of that run. Promotion systems that require the current head must also check it when accepting a release.

An image can exist in GHCR when signing, verification or recording fails. Require the successful release record for promotion. Check the registry signature and package read access if the readback fails. After resolving the failure, run all jobs again while the reviewed SHA is current so the build, tests, publication and signature refer to the same attempt. A fresh dispatch or a full rebuild can produce different bytes because upstream image tags, package repositories and frontend build timestamps can change.

A successful read by the publisher establishes image contents and provenance. Each deployment repository must separately confirm its own read access to the package. A deployment and a running service health check require the consuming environment. GitHub's run and artifact retention policies govern availability of the downloadable records.

For local validation run `actionlint .github/workflows/publish-image.yml .github/workflows/test-http-consumer.yml` and `python3 -m unittest discover -s tests/release -v` with Bash, jq, sha256sum and PyYAML available. The tests exercise the Bash image and publishing steps using real jq and checksums, fake registry, GitHub CLI and Docker commands, and synthetic TRX reports. A hosted run exercises the real Dockerfile, registry and signing services.

## Employee sign-in checks

The Linux pull request job runs the consent page against an isolated in-memory test host and runs the profile and provisioning cases with Auth. The publication job uses the same selector on the reviewed revision. A successful earlier pull request run cannot replace this check. Both jobs have a 50-minute limit.

The three suites currently exercise 56 profile cases, 21 provisioning cases and 10 owner consent cases. The [release checker](../tests/release/check_product_tests.py) requires a consistent run summary, distinct test IDs and distinct display names for the reviewed rows of each method. Give long inputs different prefixes because xUnit truncates their display names. When cases change, compare the new rows with the intended scenarios and update `LOGIN_CASES` and the report tests in the same review.

To repeat the consent check on the Linux test runner, use a new directory each time.

```sh
python3 tests/release/check_product_tests.py "$RUNNER_TEMP/consent-results" \
  --project Korat.Cloud.IntegrationTests
```

This check uses the test host's local development certificates. It needs no external provider, production account or shared database. The Auth job also needs its private PostgreSQL 16 cluster and test broker. The fixtures test the return destination after sign-in, personal Space creation and which Spaces the owner can select. They do not establish that a company identity provider is configured or that a separate client has connected.
