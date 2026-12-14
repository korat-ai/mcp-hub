"""Run release-critical product suites and reject incomplete VSTest reports."""
from collections import Counter
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET


SUITES = {
    "Korat.Auth.Tests": (
        "OrganizationPublicationWebTests", "OrganizationSharingWebTests", "OrganizationSsoProofTests",
        "MemberConsentPageTests", "SentryScrubTests", "AuditChainTests", "AuditDetailsTests",
        "WebLanguageTests", "ResendEmailSenderTests", "ResendEmailChangeEmailSenderTests",
        "PublicationSourceRevisionTests", "SpaceMcp.SharedServiceAccessTests", "SpaceMcp.PublicationReviewTests",
        "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.ConsumerDeliveryLegTests",
        "SpaceMcp.SessionAdmissionCharacterizationTests", "SpaceMcp.MemberCatalogTests",
        "SpaceMcp.ConsumerSessionPageTests",
    ),
    "Korat.Cloud.ContractTests": ("AccessRequestDefinitionChangeContractTests",),
    "Korat.Persistence.Tests": (
        "DbEnforcedInvariantsTests", "OrganizationDirectoryTests", "McpServerHttpCloudPostgresTests",
        "SpaceMcpSentinelReaperPostgresTests", "GrantRepositoryTests", "MemberActivationStorageTests",
    ),
}


def check_trx(path: Path, required: set[str]) -> None:
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            definitions[test.attrib["id"]] = method.attrib["className"].split(",")[0]

    passed = Counter()
    for result in root.findall("./{*}Results/{*}UnitTestResult"):
        name = definitions.get(result.attrib["testId"])
        if name not in required or result.get("outcome") != "Passed":
            raise ValueError(f"{path.name} has an unexpected result for {name}: {result.get('outcome')}")
        passed[name] += 1
    missing = required.difference(passed)
    if missing:
        raise ValueError(f"{path.name} lacks passing results for {', '.join(sorted(missing))}")
    for name, count in sorted(passed.items()):
        print(f"{name} passed {count} cases")


def main(directory: Path) -> None:
    directory.mkdir(parents=True, exist_ok=False)
    for project, classes in SUITES.items():
        required = {f"{project}.{name}" for name in classes}
        test_filter = "|".join(f"FullyQualifiedName~{name}." for name in sorted(required))
        report = f"{project}.trx"
        subprocess.run([
            "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter", test_filter,
            "--logger", f"trx;LogFileName={report}", "--results-directory", str(directory),
        ], check=True)
        check_trx(directory / report, required)


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve())
