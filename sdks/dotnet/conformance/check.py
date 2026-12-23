"""Exercise the .NET publisher package from an isolated, offline consumer."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


here = Path(__file__).resolve().parent
sdk = here.parent
root = sdk.parents[1]
library = sdk / "Korat.Publisher"
tests = sdk / "Korat.Publisher.Tests"


def test(work):
    subprocess.run(["dotnet", "test", str(tests), "-c", "Release", "--results-directory", str(work),
                    "--logger", "trx;LogFileName=publisher.trx"], cwd=root, check=True)
    report = ET.parse(work / "publisher.trx")
    results = report.findall("./{*}Results/{*}UnitTestResult")
    required = {
        "TypedHandlerConformsToPortableRunbooksFixture",
        "ExistingMcpConformsAndCannotReachUnselectedTool(reviewed: True)",
        "ExistingMcpConformsAndCannotReachUnselectedTool(reviewed: False)",
        "ReviewedAdapterRejectsEachIndependentChange(field: \"input-schema\")",
        "ReviewedAdapterCapturesMutableReviewBeforeAwaitingDiscovery(sourceMatchesLateReview: True)",
        "ReviewedAdapterCapturesMutableReviewBeforeAwaitingDiscovery(sourceMatchesLateReview: False)",
        "ReviewedAdapterDiscoversAgainOnCreationAndKeepsUpstreamHostOwned",
    }
    prefix = "Korat.Publisher.Tests.PublisherTests."
    passed = {r.attrib["testName"].removeprefix(prefix) for r in results if r.get("outcome") == "Passed"}
    if not required <= passed or len(passed) != len(results):
        raise RuntimeError(f"Unexpected test results or missing publisher checks: {sorted(required - passed)}")


def copy_dependencies(feed):
    # Copy only the dependencies resolved for the library. Never let a cached
    # copy of the publisher package satisfy the consumer's package reference.
    assets = json.loads((library / "obj/project.assets.json").read_text())
    for package in assets["libraries"].values():
        if package["type"] != "package":
            continue
        path = Path(package["path"])
        archive = path / f"{path.parent.name}.{path.name}.nupkg"
        source = next(Path(d) / archive for d in assets["packageFolders"] if (Path(d) / archive).is_file())
        shutil.copyfile(source, feed / archive.name)


def consume(work, feed):
    copy_dependencies(feed)
    for source in (root / "global.json", sdk.parent / "conformance/runbooks-v1.json",
                   tests / "InMemoryMcp.cs", sdk / "Runbooks.Example/RunbooksPublisher.cs", here / "Program.cs"):
        shutil.copyfile(source, work / source.name)
    shutil.copyfile(here / "Consumer.csproj.in", work / "Consumer.csproj")
    (work / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    subprocess.run(["dotnet", "restore", "--source", str(feed), "--packages", str(work.parent / "packages"),
                    "--configfile", "NuGet.Config"], cwd=work, check=True)
    subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore"], cwd=work, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--previous", type=Path, help="Also exercise an upgrade and rollback from this 0.1.0 package")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="publisher-dotnet-") as temp:
        work = Path(temp)
        test(work)
        feed = work / "feed"
        subprocess.run(["dotnet", "pack", str(library), "-c", "Release", "--no-build",
                        "--output", str(feed)], cwd=root, check=True)
        consumer = work / "consumer"
        consumer.mkdir()
        consume(consumer, feed)
        if args.previous:
            mirror = work / "mirror"
            mirror.mkdir()
            copy_dependencies(mirror)
            subprocess.run([sys.executable, "-IB", str(here / "offline/check.py"),
                            "--previous", str(args.previous.resolve()),
                            "--current", str(feed / "Korat.Publisher.0.2.0.nupkg"),
                            "--mirror", str(mirror)], cwd=root, check=True)
