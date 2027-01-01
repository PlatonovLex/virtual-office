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
    print("Runtime bootstrap:", runtime.returncode, repr(runtime.stderr[:350]))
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
if child.returncode or "PASS workspace isolation probe" not in lines or not lines or not re.fullmatch(
        r"PASS \d+ scoped code store assertions \(disposable fixture only\)", lines[-1]):
    # Never echo arbitrary process output or workflow commands.
    for line in child.stderr.splitlines():
        if re.fullmatch(rb"(?:bwrap|setpriv|drop|sudo): [a-zA-Z0-9 /._():,'-]{1,220}",line):
            print("Namespace setup:",line.decode("ascii"))
    for hint in [b"Creating new namespace", b"Operation not permitted", b"No such file", b"Permission denied",
                 b"FileNotFoundException", b"DllNotFoundException", b"SqliteException", b"globalization", b"libhost", b"Unexpected worker", b"unshare", b"map", b"mount", b"capabilities", b"bwrap:", b"setpriv:", b"drop:", b"sudo:", b"socket", b"Exception", b"Access", b"read-only", b"libc", b"could not be found"]:
        if hint in child.stderr:
            print("Worker diagnostic:", hint.decode())
    print("Worker exit:", child.returncode)
    for line in child.stderr.splitlines():
        if re.fullmatch(rb"[a-zA-Z0-9 /._():,'-]{1,180}",line) and b"Permission denied" in line:
            print("Worker startup:",line.decode("ascii"))
    print("Last fixture milestone:", sum(line.startswith("PASS ") for line in lines))
    raise SystemExit("Isolated test worker failed")
print("PASS isolated workspace: network, mounts, environment and SQLite")
for line in lines:
    if re.fullmatch(r"PASS backlog contract [A-Z][A-Za-z0-9]{1,51}Contract", line):
        print(line)
print(lines[-1])
