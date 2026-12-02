"""Structure test for the NuGet lock files and for locked restores.

The test fails when:
  - a project file under review-host/ has no packages.lock.json beside it, or the file does not parse, or it lacks the
    `net10.0` target or the `net10.0/linux-x64` target (one lock file has to cover the plain restore and the linux-x64 restore),
  - a package reference of a project has no direct entry in its lock file,
  - review-host/Directory.Build.props does not set RestorePackagesWithLockFile and RuntimeIdentifiers (linux-x64),
  - a `dotnet restore` in a workflow, in action.yml or in a script under .github/scripts or tools does not pass --locked-mode,
  - a `dotnet build`, `publish`, `test`, `run` or `pack` there restores without RestoreLockedMode=true (a command with
    --no-restore or --no-build does not restore).
It reads files as text and needs no .NET SDK.
"""
import json
import pathlib
import re
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[3]
REVIEW_HOST = ROOT / "review-host"

DOTNET = re.compile(r'(?:\bdotnet|"\$\{dotnet_cmd\}")\s+(restore|build|publish|test|run|pack)\b')
# A segment of a command ends at a blank line or at the start of the next workflow step.
STEP_END = re.compile(r"\n\s*\n|\n {4,8}- ")


def without_comments(text):
    """Drops comment lines and echo lines (messages that name a dotnet command are not commands)."""
    return "\n".join(line for line in text.split("\n") if not line.lstrip().startswith(("#", "echo ")))


def restoring_commands(text):
    """Yields (verb, segment) for each dotnet command that restores or can restore."""
    text = without_comments(text)
    matches = list(DOTNET.finditer(text))
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(text)
        segment = text[match.start():end]
        stop = STEP_END.search(segment)
        if stop:
            segment = segment[:stop.start()]
        yield match.group(1), " ".join(segment.split())


def violations(text):
    found = []
    for verb, segment in restoring_commands(text):
        if verb == "restore":
            if "--locked-mode" not in segment:
                found.append(segment)
        elif "--no-restore" in segment or ("--no-build" in segment and verb in ("test", "run")):
            continue
        elif "RestoreLockedMode=true" not in segment:
            found.append(segment)
    return found


def scanned_files():
    files = sorted((ROOT / ".github" / "workflows").glob("*.yml"))
    files.append(ROOT / "action.yml")
    files += sorted((ROOT / ".github" / "scripts").glob("*.sh"))
    files += sorted((ROOT / "tools").rglob("*.sh"))
    return files


class LockFileTests(unittest.TestCase):
    def projects(self):
        found = sorted(REVIEW_HOST.rglob("*.csproj"))
        self.assertGreaterEqual(len(found), 7)
        return found

    def test_every_project_has_a_lock_file_with_both_targets(self):
        for project in self.projects():
            lock = project.parent / "packages.lock.json"
            self.assertTrue(lock.is_file(), f"{lock.relative_to(ROOT)} is missing")
            data = json.loads(lock.read_text(encoding="utf-8"))
            self.assertEqual(data.get("version"), 1, f"{lock.name} version")
            targets = set(data.get("dependencies", {}))
            self.assertEqual(targets, {"net10.0", "net10.0/linux-x64"}, f"{lock.relative_to(ROOT)} targets")

    def test_every_package_reference_is_locked(self):
        for project in self.projects():
            names = re.findall(r'<PackageReference\s+Include="([^"]+)"', project.read_text(encoding="utf-8"))
            lock = json.loads((project.parent / "packages.lock.json").read_text(encoding="utf-8"))
            # The runtime target lists the runtime-specific packages only; the plain target holds every direct package.
            packages = lock["dependencies"]["net10.0"]
            for name in names:
                self.assertIn(name, packages, f"{name} is not in the {project.name} lock file")
                self.assertEqual(packages[name]["type"], "Direct", f"{name} in {project.name}")

    def test_props_enables_lock_files_and_the_runtime_target(self):
        props = (REVIEW_HOST / "Directory.Build.props").read_text(encoding="utf-8")
        self.assertIn("<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>", props)
        self.assertIn("<RuntimeIdentifiers>linux-x64</RuntimeIdentifiers>", props)

    def test_no_project_turns_lock_files_off(self):
        for project in self.projects():
            text = project.read_text(encoding="utf-8")
            self.assertNotIn("RestorePackagesWithLockFile", text, project.name)
            self.assertNotIn("RestoreLockedMode", text, project.name)


class LockedModeTests(unittest.TestCase):
    def test_every_restoring_dotnet_command_is_locked(self):
        seen = 0
        for path in scanned_files():
            text = path.read_text(encoding="utf-8")
            seen += len(list(restoring_commands(text)))
            for segment in violations(text):
                self.fail(f"{path.relative_to(ROOT)}: not in locked mode: {segment}")
        self.assertGreaterEqual(seen, 10, "the scanner found too few dotnet commands")

    def test_the_release_scripts_are_locked(self):
        build = (ROOT / ".github" / "scripts" / "build-release.sh").read_text(encoding="utf-8")
        self.assertIn("-p:RestoreLockedMode=true", build)
        # Without it the single-file publish adds the implicit ILLink.Tasks package, which no lock file holds (NU1004).
        self.assertIn("-p:EnableSingleFileAnalyzer=false", build)
        sbom = (ROOT / ".github" / "scripts" / "generate-sbom.sh").read_text(encoding="utf-8")
        self.assertIn("-r linux-x64 --locked-mode", sbom)

    def test_the_scanner_catches_unlocked_commands(self):
        bad = [
            "run: dotnet restore review-host/ReviewHost.slnx",
            "run: dotnet build review-host/ReviewHost.slnx -c Release",
            'dotnet publish a.csproj -c Release \\\n  -r linux-x64 -o out',
            '"${dotnet_cmd}" restore "${project}" -r linux-x64',
            "run: |\n  dotnet restore a.slnx --locked-mode\n  dotnet build a.slnx -c Release",
            "run: >\n  dotnet run --project tools/X -c Release --\n  --check",
        ]
        for text in bad:
            self.assertTrue(violations(text), text)

    def test_the_scanner_accepts_locked_commands(self):
        good = [
            "run: dotnet restore a.slnx --locked-mode",
            "run: dotnet build a.slnx -c Release -p:RestoreLockedMode=true",
            "run: dotnet build a.slnx -c Release --no-restore",
            "run: dotnet test a.slnx -c Release --no-build",
            '"${dotnet_cmd}" publish a.csproj -r linux-x64 -p:RestoreLockedMode=true \\\n  -o out',
            "# dotnet restore in a comment\nrun: dotnet tool install CycloneDX --version 1.0.0",
        ]
        for text in good:
            self.assertEqual(violations(text), [], text)


if __name__ == "__main__":
    unittest.main()
