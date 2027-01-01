"""CI-only .NET worker. No checkout, inherited environment, host home or network in the test namespace."""
import os
import pathlib
import re
import shutil
import socket
import subprocess
import sys

if os.environ.get("GITHUB_ACTIONS") != "true" or sys.platform != "linux" or os.geteuid() == 0:
    raise SystemExit("Requires a non-root hosted Linux runner")
dotnet = pathlib.Path(shutil.which("dotnet")).resolve()
payload = pathlib.Path(sys.argv[1]).resolve(strict=True)
if not payload.is_relative_to(pathlib.Path(os.environ["RUNNER_TEMP"]).resolve()) or not (payload / "EngineeringCodeStoreContract.dll").is_file():
    raise SystemExit("Not a published test bundle")
payload.chmod(0o755)
for path in payload.rglob("*"):
    if path.is_symlink() or path.name.startswith(".") or path.suffix in {".db", ".sqlite", ".pem", ".key"}:
        raise SystemExit("Unexpected file in bundle")
command = [
    # Runner bootstrap enters the namespaces before dropping all capabilities.
    "/usr/bin/sudo", "-n", "/usr/bin/bwrap", "--unshare-net", "--unshare-ipc",
    "--unshare-pid", "--unshare-uts", "--new-session", "--die-with-parent", "--ro-bind", "/usr/bin/setpriv", "/drop",
    "--cap-add", "CAP_SETUID", "--cap-add", "CAP_SETGID", "--cap-add", "CAP_SETPCAP",
    "--clearenv", "--ro-bind", "/usr/lib", "/usr/lib", "--ro-bind", "/usr/lib", "/lib",
    "--ro-bind", "/usr/lib64", "/lib64",
    "--ro-bind", str(dotnet), "/runtime/dotnet",
    "--ro-bind", str(dotnet.parent / "host"), "/runtime/host",
    "--ro-bind", str(dotnet.parent / "shared"), "/runtime/shared",
    "--ro-bind", str(payload), "/app", "--proc", "/proc", "--dev", "/dev",
    "--perms", "1777", "--tmpfs", "/tmp", "--perms", "0777", "--dir", "/tmp/qa/.runs/code-store-isolated",
    "--chmod", "1777", "/tmp", "--chmod", "0777", "/tmp/qa/.runs/code-store-isolated", "--chdir", "/tmp",
    "--chmod", "0755", "/", "--chmod", "0755", "/usr", "--chmod", "0755", "/runtime",
    "--chmod", "0755", "/tmp/qa", "--chmod", "0755", "/tmp/qa/.runs",
    "--setenv", "HOME", "/tmp", "--setenv", "DOTNET_EnableDiagnostics", "0",
    "--setenv", "VO_ISOLATED", "1", "--", "/drop", "--reuid=65534", "--regid=65534", "--clear-groups",
    "--no-new-privs", "--bounding-set=-all", "--inh-caps=-all", "--ambient-caps=-all", "--", "/runtime/dotnet", "/app/EngineeringCodeStoreContract.dll",
    "/tmp/qa/.runs/code-store-isolated", "/app/schema.sql"
]
# Verify the runtime alone before executing any project code.
runtime = subprocess.run(command[:command.index("/app/EngineeringCodeStoreContract.dll")] + ["--list-runtimes"],
                         stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env={}, timeout=30)
if runtime.returncode or b"Microsoft.NETCore.App" not in runtime.stdout:
    print("Runtime bootstrap failed:", runtime.returncode)
    raise SystemExit("Cannot start isolated runtime")
# Positive control outside the namespace. Never connect to the actual office.
with socket.socket() as listener:
    listener.bind(("127.0.0.1", 5187))
    listener.listen()
    with socket.create_connection(listener.getsockname(), timeout=2):
        listener.accept()[0].close()
    child = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           env={"GIT_ASKPASS": "fixture", "VO_HOST_CANARY": "fixture"}, timeout=240)
lines = child.stdout.decode("utf-8", "replace").splitlines()
required = {
    "PASS workspace isolation probe",
    "PASS trusted SQLite refusal event matches formatter without synthetic marker",
    "PASS trusted SQLite test event matches formatter without runner output",
    "PASS terminal requires isolated evidence for current head",
}
if child.returncode or not required.issubset(lines) or not lines or not re.fullmatch(
        r"PASS \d+ scoped code store assertions \(disposable fixture only\)", lines[-1]):
    # Never echo arbitrary process output or workflow commands.
    print("Worker exit:", child.returncode)
    print("Last fixture milestone:", sum(line.startswith("PASS ") for line in lines))
    raise SystemExit("Isolated test worker failed")
print("PASS verified store integration: rejection, test event and terminal")
print("PASS isolated workspace: network, mounts, environment and SQLite")
for line in lines:
    if re.fullmatch(r"PASS backlog contract [A-Z][A-Za-z0-9]{1,51}Contract", line):
        print(line)
print(lines[-1])
