"""Untimed check: the original build without analyzers must write the same test output files as a normal build.

Usage: original_build_outputs.py MANIFEST WORKLOAD CHECKOUT TOOL_LOG OUTPUT [PATCH]
The option's build arguments come from the log of a Rmut run with RMUT_PROFILE_PHASES=1, so both use the same command."""
import hashlib, json, shutil, subprocess, sys
from pathlib import Path
import run

NORMAL = ["--disable-build-servers", "--nologo"]


def build(spec, checkout, manifest, patch, output, name, options, *, seeded=False):
    # Portable symbols and some assemblies contain the path, so both builds use the same one.
    work = output / "work"
    shutil.rmtree(work, ignore_errors=True)
    run.extract_source(spec, work, checkout, manifest)
    project = work / spec["test_project"]
    if seeded:
        # Rmut's edited build starts from the outputs of the seed build, without the SDK's markers.
        with (output / f"{name}-seed.log").open("w") as log:
            subprocess.run(["dotnet", "build", str(project), *options], cwd=project.parent, env=run.ENV, stdout=log, stderr=log, check=True)
        for marker in work.rglob("*.BuildWithSkipAnalyzers"):
            marker.unlink()
    if patch:
        subprocess.run(["git", "apply", str(patch.resolve())], cwd=work, check=True)
    with (output / f"{name}.log").open("w") as log:
        subprocess.run(["dotnet", "build", str(project), *options], cwd=project.parent, env=run.ENV, stdout=log, stderr=log, check=True)
    for option in options:
        if option.startswith("-p:SharedCompilationId="):
            sdk = subprocess.run(["dotnet", "--info"], cwd=work, capture_output=True, text=True, check=True).stdout
            base = next(line.split("Base Path:")[1].strip() for line in sdk.splitlines() if "Base Path:" in line)
            subprocess.run(["dotnet", "exec", f"{base}/Roslyn/bincore/VBCSCompiler.dll",
                            f"-pipename:{option.split('=')[1]}", "-shutdown"], check=True)
    files = project.parent / "bin"
    return {str(path.relative_to(files)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in sorted(files.rglob("*")) if path.is_file()}


def differences(first, second):
    return sorted(name for name in first.keys() | second.keys() if first.get(name) != second.get(name))


def option_arguments(log):
    prefix = "Original build arguments: "
    found = [json.loads(line.removeprefix(prefix)) for line in log.splitlines() if line.startswith(prefix)]
    if len(found) != 1 or found[0][0] != "build":
        raise ValueError(f"Expected one original build in the log, found {len(found)}")
    return found[0][2:]


def main():
    manifest, workload, checkout, log, output = Path(sys.argv[1]), sys.argv[2], *map(Path, sys.argv[3:6])
    patch = Path(sys.argv[6]) if len(sys.argv) > 6 else None
    spec = json.loads(manifest.read_text())[workload]
    options = [*NORMAL, "--framework", "net10.0", "-p:RunAnalyzers=false", "-maxcpucount:1", "-property:ProvideCommandLineArgs=true"]
    if "-p:RunAnalyzers=false" not in options:
        raise ValueError("The logged build keeps analyzers on")
    output.mkdir(parents=True)
    output = output.resolve()
    hook = "-p:CustomAfterMicrosoftCommonTargets="
    for index, option in enumerate(options):
        if option.startswith(hook):
            # Rmut deleted its own copy of this file. Its log line contains the text.
            copy = output / "restart.targets"
            copy.write_text(next(json.loads(line.split(": ", 1)[1]) for line in log.read_text().splitlines()
                                 if line.startswith("Original build targets: ")))
            options[index] = hook + str(copy)
    framework = options[options.index("--framework"):][:2]
    normal = build(spec, checkout, manifest, patch, output, "normal", [*NORMAL, *framework])
    option = build(spec, checkout, manifest, patch, output, "option", options,
                   seeded="--project-build-artifacts" in spec["rmut_args"])
    different = differences(normal, option)
    shutil.rmtree(output / "work")
    run.write_json(output / "comparison.json", {"options": options, "files": len(normal), "different": different})
    print(f"Original build outputs: {len(normal)} files, {len(different)} different {different}")
    if different or not normal:
        raise SystemExit("The build without analyzers changed the test output")


if __name__ == "__main__":
    main()
