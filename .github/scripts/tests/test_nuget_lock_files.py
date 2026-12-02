"""Structure test for the NuGet lock files and for locked restores.

The test fails when:
  - a project file under review-host/ has no packages.lock.json beside it, or the file does not parse, or it lacks the
    `net10.0` target, the `net10.0/linux-x64` target or the `net10.0/linux-arm64` target (one lock file has to cover the plain restore
    and the restore of each release architecture, and the two runtime targets list the same packages),
  - a package reference of a project has no direct entry in its lock file,
  - review-host/Directory.Build.props does not set RestorePackagesWithLockFile and RuntimeIdentifiers (linux-x64;linux-arm64),
  - a `dotnet restore -r` or `--runtime` in a workflow or script (it replaces the RuntimeIdentifiers list with one identifier, which does
    not match the lock files; the restores of the release pass -p:RuntimeIdentifier=<rid> instead),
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

DOTNET = re.compile(r'(?:\bdotnet(?:\.exe)?|"\$\{dotnet_cmd\}")\s+(restore|build|publish|test|run|pack|msbuild|format|clean|watch|vstest)\b')
# A segment of a command ends at a blank line or at the start of the next workflow step.
STEP_END = re.compile(r"\n\s*\n|\n {4,8}- ")


def without_comments(text):
    """Drops comment lines. An echo line is kept: it can hold a command (`echo x && dotnet build`)."""
    return "\n".join(line for line in text.split("\n") if not line.lstrip().startswith("#"))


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
        elif verb == "clean":
            continue  # clean does not restore
        elif "--no-restore" in segment or ("--no-build" in segment and verb in ("test", "run", "vstest")):
            continue
        elif "RestoreLockedMode=true" not in segment:
            found.append(segment)
    return found


def scanned_files():
    files = sorted((ROOT / ".github" / "workflows").glob("*.yml"))
    files.append(ROOT / "action.yml")
    files += sorted(p for p in (ROOT / ".github" / "scripts").rglob("*.sh") if "tests" not in p.relative_to(ROOT / ".github" / "scripts").parts)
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
            self.assertEqual(targets, {"net10.0", "net10.0/linux-x64", "net10.0/linux-arm64"}, f"{lock.relative_to(ROOT)} targets")
            # The runtime-specific packages of the two release architectures are the same packages at the same versions.
            self.assertEqual(data["dependencies"]["net10.0/linux-x64"], data["dependencies"]["net10.0/linux-arm64"], f"{lock.relative_to(ROOT)} runtime targets")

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
        self.assertIn("<RuntimeIdentifiers>linux-x64;linux-arm64</RuntimeIdentifiers>", props)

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
        self.assertIn('-r "${rid}"', build)
        sbom = (ROOT / ".github" / "scripts" / "generate-sbom.sh").read_text(encoding="utf-8")
        self.assertIn('"-p:RuntimeIdentifier=${rid}" --locked-mode', sbom)

    def test_no_restore_replaces_the_runtime_identifiers_list(self):
        # `dotnet restore -r <rid>` sets RuntimeIdentifiers to that one identifier, so a locked restore that uses it does not match a lock file
        # that holds both release architectures (NU1004), and an unlocked one rewrites the lock files down to one target.
        for path in scanned_files():
            for command in re.findall(r'(?:\bdotnet(?:\.exe)?|"\$\{dotnet_cmd\}")\s+restore\b[^\n]*', without_comments(path.read_text(encoding="utf-8"))):
                self.assertNotRegex(command, r"\s(-r|--runtime)\s", f"{path.relative_to(ROOT)}: {command}")

    def test_the_scanner_reads_scripts_in_subfolders(self):
        files = scanned_files()
        scripts = ROOT / ".github" / "scripts"
        self.assertIn(scripts / "build-release.sh", files)
        self.assertTrue(all("tests" not in f.relative_to(scripts).parts for f in files if scripts in f.parents))
        nested = sorted(p for p in scripts.rglob("*.sh") if p.parent != scripts and "tests" not in p.relative_to(scripts).parts)
        for path in nested:
            self.assertIn(path, files)

    def test_an_echo_line_is_scanned(self):
        self.assertEqual(len(list(restoring_commands('echo "x" && dotnet build a.slnx'))), 1)

    def test_the_scanner_catches_unlocked_commands(self):
        bad = [
            "run: dotnet restore review-host/ReviewHost.slnx",
            "run: dotnet build review-host/ReviewHost.slnx -c Release",
            'dotnet publish a.csproj -c Release \\\n  -r linux-x64 -o out',
            '"${dotnet_cmd}" restore "${project}" -r linux-x64',
            "run: |\n  dotnet restore a.slnx --locked-mode\n  dotnet build a.slnx -c Release",
            "run: >\n  dotnet run --project tools/X -c Release --\n  --check",
            'echo "building" && dotnet build a.slnx -c Release',
            "run: dotnet msbuild a.csproj -t:Restore",
            "run: dotnet format a.slnx",
            "run: dotnet watch run --project a.csproj",
            "run: dotnet vstest a.dll",
            "run: dotnet.exe build a.slnx -c Release",
            "run: dotnet.exe restore a.slnx",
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
            "run: dotnet clean a.slnx",
            "run: dotnet msbuild a.csproj -p:RestoreLockedMode=true",
            "run: dotnet.exe restore a.slnx --locked-mode",
            "# dotnet restore in a comment\nrun: dotnet tool install CycloneDX --version 1.0.0",
        ]
        for text in good:
            self.assertEqual(violations(text), [], text)


if __name__ == "__main__":
    unittest.main()
