#!/usr/bin/env python3
"""Adversarial tests of component coverage categorization and fail-closed gates."""
import os
import subprocess
import sys
import tempfile
from pathlib import Path

SCRIPT = Path(__file__).with_name("report-component-coverage.py")

SAMPLE = """<coverage line-rate="1" branch-rate="1"><packages>
<package name="FamilyTree.Domain"><classes>
<class filename="src/FamilyTree.Domain/A.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="50% (1/2)"/>
<line number="2" hits="0"/>
</lines></class>
<class filename="src/FamilyTree.Domain/A.cs"><lines>
<line number="1" hits="1"/>
</lines></class>
</classes></package>
<package name="FamilyTree.Api"><classes>
<class filename="src/FamilyTree.Api/Program.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.Persistence"><classes>
<class filename="src/FamilyTree.Persistence/Store.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.Web"><classes>
<class filename="src/FamilyTree.Web/Page.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.Mcp"><classes>
<class filename="src/FamilyTree.Mcp/Host.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.ServiceDefaults"><classes>
<class filename="src/FamilyTree.ServiceDefaults/Defaults.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.SyntheticDemo"><classes>
<class filename="src/FamilyTree.SyntheticDemo/Catalog.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.RecoveryTool"><classes>
<class filename="tools/recovery/RecoveryCommand.cs"><lines>
<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>
</lines></class></classes></package>
<package name="FamilyTree.Tests"><classes>
<class filename="tests/FamilyTree.Tests/Example.cs"><lines><line number="1" hits="1"/>
</lines></class></classes></package>
</packages></coverage>"""


def check(xml, expected, *params):
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp) / "cov.xml"
        path.write_text(xml, encoding="utf-8")
        env = dict(os.environ, GITHUB_STEP_SUMMARY=str(Path(temp) / "summary.md"))
        result = subprocess.run([sys.executable, str(SCRIPT), str(path), *params],
                                capture_output=True, text=True, check=False, env=env)
        assert result.returncode == expected, (result.stdout, result.stderr, expected)
        summary = Path(env["GITHUB_STEP_SUMMARY"])
        return result.stdout + result.stderr + (summary.read_text(encoding="utf-8") if summary.exists() else "")


if __name__ == "__main__":
    output = check(SAMPLE, 0)
    assert "FamilyTree.Domain: lines=50.0% (2 lines)" in output, output
    assert "FamilyTree.Api: lines=100.0% (1 lines)" in output, output
    assert "FamilyTree.Web: lines=100.0% (1 lines)" in output, output
    assert "branches=50.0% (2 conditions)" in output, output
    assert "FamilyTree.Recovery: lines=100.0% (1 lines)" in output, output
    missing_recovery = SAMPLE.replace(
        '<package name="FamilyTree.RecoveryTool"><classes>\n'
        '<class filename="tools/recovery/RecoveryCommand.cs"><lines>\n'
        '<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>\n'
        '</lines></class></classes></package>\n', "")
    assert missing_recovery != SAMPLE
    missing_output = check(missing_recovery, 1)
    assert "FamilyTree.Recovery" in missing_output, missing_output
    check(SAMPLE, 0, "--min-component", "Api=90")
    check(SAMPLE, 0, "--min-component-branch", "Domain=50")
    check(SAMPLE, 1, "--min-component-branch", "Domain=90")
    check(SAMPLE, 0, "--min-overall-line", "50")
    check(SAMPLE, 0, "--min-overall-branch", "80")
    check(SAMPLE, 1, "--min-overall-branch", "90")
    for option in ("--min-overall-line", "--min-overall-branch"):
        for invalid in ("nan", "inf", "-inf", "-1", "101"):
            check(SAMPLE, 2, f"{option}={invalid}")
        check(SAMPLE, 0, f"{option}=0")
        check(SAMPLE, 1, f"{option}=100")
    components = ("Domain", "Persistence", "Api", "Web", "Mcp", "ServiceDefaults", "SyntheticDemo", "Recovery")
    all_covered = '<coverage line-rate="1" branch-rate="1"><packages>' + "".join(
        f'<package name="FamilyTree.{component}"><classes>'
        f'<class filename="src/FamilyTree.{component}/Test.cs"><lines>'
        '<line number="1" hits="1" branch="true" '
        'condition-coverage="100% (1/1)"/></lines></class></classes></package>'
        for component in components
    ) + '</packages></coverage>'
    gates = [item for component in components
             for item in ("--min-component", f"{component}=90")]
    check(all_covered, 0, *gates)
    # Each architecture gate must independently fail on missing coverage.
    # A low Domain fixture alone cannot prove that the other gates work.
    for missing in components:
        package = (
            f'<package name="FamilyTree.{missing}"><classes>'
            f'<class filename="src/FamilyTree.{missing}/Test.cs"><lines>'
            '<line number="1" hits="1" branch="true" '
            'condition-coverage="100% (1/1)"/></lines></class></classes></package>'
        )
        incomplete = all_covered.replace(package, "")
        assert incomplete != all_covered, f"fixture missing {missing}"
        output = check(incomplete, 1, *gates)
        assert f"FamilyTree.{missing}" in output, output
    check(SAMPLE, 1, *gates)
    check(SAMPLE, 1, "--min-component", "Domain=90")
    check(SAMPLE, 0, "--min-component", "Web=90")
    check(SAMPLE, 2, "--min-component", "Tests=90")
    check(SAMPLE, 2, "--min-component", "Domain=101")
    check(SAMPLE, 2, "--min-component", "Domain=nan")
    check(SAMPLE, 2, "--min-component", "Api=90", "--min-component", "Api=95")
    check(SAMPLE.replace('hits="0"', 'hits="-1"'), 2)
    check(SAMPLE.replace('number="2"', 'number="x"'), 2)
    check(SAMPLE.replace("50% (1/2)", "150% (3/2)"), 2)
    check(SAMPLE.replace('<line number="2" hits="0"/>',
        '<line number="2" hits="0" branch="true" condition-coverage="unknown"/>'), 2)
    check(SAMPLE.replace('<line number="2" hits="0"/>',
        '<line number="2" hits="0" branch="true"/>'), 2)
    check(SAMPLE.replace('branch="true"', 'branch="TRUE"'), 0)
    check(SAMPLE.replace('branch="true"', 'branch="unknown"'), 2)
    check(SAMPLE.replace('condition-coverage="50% (1/2)"', 'condition-coverage="missing"'), 2)
    check(SAMPLE, 0, "--min-component-branch", "Api=90")
    branchless_api = SAMPLE.replace(
        '<line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>',
        '<line number="1" hits="1"/>', 1)
    check(branchless_api, 1, "--min-component-branch", "Api=90")
    output = check(branchless_api, 0, "--min-component-branch", "Api=90",
                   "--allow-branchless", "Api")
    assert "FamilyTree.Api: branchless exemption (explicitly allowed)" in output, output
    assert "branchless exemption (explicitly allowed)" in output, output
    assert "Not measured (branchless exemption: explicitly allowed)" in output, output
    check(SAMPLE, 1, "--min-component-branch", "Domain=90",
          "--allow-branchless", "Domain")
    check(SAMPLE, 0, "--allow-branchless", "Api")
    check(SAMPLE, 2, "--allow-branchless", "Unknown")
    no_branches = SAMPLE.replace(' branch="true" condition-coverage="50% (1/2)"', '')
    check(no_branches, 0, "--min-component-branch", "Domain=90",
          "--allow-branchless", "Domain")
    check(no_branches, 1, "--min-overall-branch", "0",
          "--min-component-branch", "Api=90", "--allow-branchless", "Api")
    branchless_complete = all_covered.replace(
        '<line number="1" hits="1" branch="true" '
        'condition-coverage="100% (1/1)"/></lines></class></classes></package>',
        '<line number="1" hits="1"/></lines></class></classes></package>', 1)
    output = check(branchless_complete, 0, "--min-overall-branch", "90",
                   "--min-component-branch", "Domain=90",
                   "--min-component-branch", "Persistence=90",
                   "--min-component-branch", "Api=90",
                   "--min-component-branch", "Web=90",
                   "--min-component-branch", "Mcp=90",
                   "--min-component-branch", "ServiceDefaults=90",
                   "--min-component-branch", "SyntheticDemo=90",
                   "--allow-branchless", "Domain")
    assert "branches=NOT MEASURED (0 conditions)" in output, output
    missing_component_branch = all_covered.replace(
        '<line number="1" hits="1" branch="true" '
        'condition-coverage="100% (1/1)"/>',
        '<line number="1" hits="1"/>', 1)
    output = check(missing_component_branch, 1, "--min-overall-branch", "0")
    assert "FamilyTree.Domain" in output and "branches=NOT MEASURED" in output, output
    check(branchless_complete, 1, "--min-overall-branch", "90",
          "--allow-branchless", "Persistence")
    check(all_covered.replace(
        '<package name="FamilyTree.Api"><classes><class filename="src/FamilyTree.Api/Test.cs">'
        '<lines><line number="1" hits="1" branch="true" condition-coverage="100% (1/1)"/>'
        '</lines></class></classes></package>', ''),
        1, "--min-component-branch", "Api=90", "--allow-branchless", "Api")
    check(SAMPLE.replace('condition-coverage="50% (1/2)"', 'condition-coverage="missing"'),
          2, "--min-component-branch", "Domain=90", "--allow-branchless", "Domain")
    # Independent C# lambda/classes can share a file and source line while
    # contributing distinct conditional branches. Never overstate branch %.
    same_line = SAMPLE.replace('<class filename="src/FamilyTree.Domain/A.cs">',
        '<class name="Parent" filename="src/FamilyTree.Domain/A.cs">', 1)
    same_line = same_line.replace(
        '</classes></package>\n<package name="FamilyTree.Api">',
        '<class name="NestedLambda" filename="src/FamilyTree.Domain/A.cs">'
        '<lines><line number="1" hits="1" branch="true" '
        'condition-coverage="0% (0/2)"/></lines></class>'
        '</classes></package>\n<package name="FamilyTree.Api">', 1)
    branch_output = check(same_line, 0)
    assert "branches=25.0% (4 conditions)" in branch_output, branch_output
    check("<notcoverage/>", 2)
    check("<coverage", 2)
    print("PASS component coverage separation, duplicate source, missing components and malformed data")
