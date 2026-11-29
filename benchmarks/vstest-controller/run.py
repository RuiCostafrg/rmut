"""Compare three fresh VSTest controllers with one reused controller."""
import argparse
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET


def run(arguments, *, cwd=None, output=None, env=None):
    with subprocess.Popen(arguments, cwd=cwd, stdout=output, stderr=subprocess.STDOUT,
                          env=env, start_new_session=True) as process:
        try:
            code = process.wait(timeout=120)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            process.wait()
            raise
        if code:
            raise subprocess.CalledProcessError(code, arguments)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--dotnet", default=shutil.which("dotnet"))
    parser.add_argument("--console", type=Path)
    parser.add_argument("--project-test", action="store_true")
    args = parser.parse_args()
    dotnet = Path(args.dotnet).resolve()
    sdk_version = subprocess.check_output([dotnet, "--version"], text=True).strip()
    sdk = dotnet.parent / "sdk" / sdk_version
    console = args.console.resolve() if args.console else sdk / "vstest.console.dll"
    repository = Path(__file__).resolve().parents[2]
    args.output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="rmut-vstest-probe-") as temporary:
        root = Path(temporary)
        fixture = root / "fixture"
        shutil.copytree(repository / "fixtures/SwitchedBenchmark", fixture,
                        ignore=shutil.ignore_patterns("bin", "obj", "TestResults"))
        test = fixture / "Subject.Tests/SubjectTests.cs"
        test.write_text(test.read_text().replace(
            "        Assert.Equal(7,",
            """        var token = System.Environment.GetEnvironmentVariable("RMUT_PROBE_TOKEN");
        if (token is not null)
        {
            var parent = System.Linq.Enumerable.Single(System.IO.File.ReadLines("/proc/self/status"),
                line => line.StartsWith("PPid:", System.StringComparison.Ordinal));
            System.IO.File.WriteAllLines(System.IO.Path.Combine(System.AppContext.BaseDirectory, "isolation.txt"),
                [token, System.Environment.ProcessId.ToString(), System.Environment.CurrentDirectory, parent[5..].Trim()]);
        }
        Assert.Equal(7,""", 1))
        project = root / "controller"
        project.mkdir()
        for name in ("Controller.csproj", "Program.cs"):
            shutil.copyfile(Path(__file__).with_name(name), project / name)
        env = os.environ | {
            "PATH": str(dotnet.parent) + os.pathsep + os.environ["PATH"],
            "DOTNET_ROOT": str(dotnet.parent),
            "DOTNET_HOST_PATH": str(dotnet),
        }
        if args.project_test:
            compare_project_test(dotnet, console, fixture, env, args.output)
            return
        with (args.output / "build.log").open("w") as log:
            run([dotnet, "build", project / "Controller.csproj", f"-p:ProbeSdk={sdk}"], output=log, env=env)
            run([dotnet, "build", fixture / "Subject.Tests/Subject.Tests.csproj"], output=log, env=env)
        built = fixture / "Subject.Tests/bin/Debug/net10.0"
        modes = ("direct", "fresh", "reuse", "reuse", "fresh", "direct")
        for block, mode in enumerate(("direct", *modes), start=-1):
            directories = [root / f"block-{block}-{index}" for index in range(3)]
            for directory in directories:
                shutil.copytree(built, directory)
            with (args.output / f"{block}-{mode}.log").open("w") as log:
                block_start = time.perf_counter()
                if mode == "direct":
                    for index, directory in enumerate(directories):
                        start = time.perf_counter()
                        run([dotnet, "exec", console, directory / "Subject.Tests.dll",
                             "--logger:trx;LogFileName=result.trx",
                             f"--resultsdirectory:{directory / 'test-results'}",
                             f"--environment:RMUT_PROBE_TOKEN={index}"],
                            cwd=directory, output=log, env=env)
                        print(f"{index} {(time.perf_counter() - start) * 1000:.1f} ms", file=log, flush=True)
                else:
                    run([dotnet, project / "bin/Debug/net10.0/Controller.dll", console, mode,
                         *(directory / "Subject.Tests.dll" for directory in directories)], output=log, env=env)
                print(f"Block wall {(time.perf_counter() - block_start) * 1000:.1f} ms", file=log)
                pids = set()
                controllers = set()
                for index, directory in enumerate(directories):
                    token, pid, cwd, controller = (directory / "isolation.txt").read_text().splitlines()
                    print(f"token={token} pid={pid} cwd={cwd} controller={controller}", file=log)
                    controllers.add(controller)
                    if token != str(index) or Path(cwd).resolve() != directory or pid in pids:
                        raise ValueError("VSTest did not use a fresh testhost in the expected workspace")
                    pids.add(pid)
                    trx_path = directory / "test-results/result.trx"
                    shutil.copyfile(trx_path, args.output / f"{block}-{mode}-{index}.trx")
                    counters = ET.parse(trx_path).find(".//{*}Counters")
                    if counters is None or counters.get("executed") != "1" or counters.get("passed") != "1":
                        raise ValueError("VSTest did not report the expected passing test")
                expected_controllers = 1 if mode == "reuse" else len(directories)
                if len(controllers) != expected_controllers or "0" in controllers or "1" in controllers:
                    raise ValueError("VSTest used an unexpected number of controller processes")



def compare_project_test(dotnet, console, fixture, env, output):
    modes = ("project", "project", "direct", "direct", "project", "direct", "project")
    with (output / "build.log").open("w") as log:
        for index in range(len(modes)):
            workspace = fixture.with_name(f"project-{index}")
            shutil.copytree(fixture, workspace)
            run([dotnet, "build", workspace / "Subject.Tests/Subject.Tests.csproj"], output=log, env=env)
    for index, mode in enumerate(modes):
        project = fixture.with_name(f"project-{index}") / "Subject.Tests"
        built = project / "bin/Debug/net10.0"
        results = project / "test-results"
        assignment = f"RMUT_PROBE_TOKEN={index}"
        if mode == "project":
            command = [dotnet, "test", project / "Subject.Tests.csproj", "--no-build", "--no-restore",
                       "--logger", "trx;LogFileName=result.trx", "--results-directory", results,
                       "--environment", assignment]
        else:
            command = [dotnet, "exec", console, built / "Subject.Tests.dll",
                       "--logger:trx;LogFileName=result.trx", f"--resultsdirectory:{results}",
                       f"--environment:{assignment}"]
        with (output / f"{index}-{mode}.log").open("w") as log:
            start = time.perf_counter()
            run(command, cwd=project, env=env, output=log)
            print(f"Project-test probe wall {(time.perf_counter() - start) * 1000:.1f} ms", file=log)
            token, pid, cwd, controller = (built / "isolation.txt").read_text().splitlines()
            print(f"token={token} pid={pid} cwd={cwd} controller={controller}", file=log)
            if token != str(index) or Path(cwd).resolve() != built:
                raise ValueError("Original test did not execute in the expected workspace")
        trx_path = results / "result.trx"
        shutil.copyfile(trx_path, output / f"{index}-{mode}.trx")
        counters = ET.parse(trx_path).find(".//{*}Counters")
        if counters is None or counters.get("executed") != "1" or counters.get("passed") != "1":
            raise ValueError("Original test did not report the expected passing test")


if __name__ == "__main__":
    main()
