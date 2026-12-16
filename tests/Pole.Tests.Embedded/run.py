#!/usr/bin/env python3
"""Run the real Pole.Server entrypoint twice with test-only hosting observation."""
import argparse
import base64
import contextlib
import hashlib
import http.client
import http.server
import json
import os
import pathlib
import secrets
import socket
import sqlite3
import ssl
import subprocess
import sys
import threading
import time
import urllib.parse

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from embedded_package import BUNDLED_FEED, SHA256, prepare, runtime_digest, verify_cache, verify_digest

BUILD_OPTIONS = ["--disable-build-servers", "--nologo", "-nodeReuse:false"]
PROJECT = "tests/Pole.Tests.Embedded/Pole.EmbeddedRestart.csproj"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2))


def command(args, log_path, env=None, timeout=900):
    with log_path.open("w") as log:
        result = subprocess.run(args, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT,
                                env=env, timeout=timeout)
    require(result.returncode == 0, f"Command failed ({result.returncode}); inspect {log_path}")


def build_observer(run, feed, cache):
    package, config_path = prepare(feed, run)
    command(["dotnet", "restore", PROJECT, "--configfile", str(config_path), "--packages", str(cache),
             *BUILD_OPTIONS], run / "embedded-restore.log")
    verify_cache(cache)
    command(["dotnet", "build", PROJECT, "-c", "Release", "--no-restore", *BUILD_OPTIONS,
             "-maxcpucount:2", "--verbosity", "quiet"], run / "embedded-build.log")
    output = ROOT / "tests/Pole.Tests.Embedded/bin/Release/net11.0"
    digest = runtime_digest(package)
    verify_digest(output / "Skrynia.dll", digest)
    return output, digest


class KubernetesFixture(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        path = urllib.parse.urlsplit(self.path).path.rstrip("/")
        if path == "/version":
            body = {"major": "1", "minor": "31", "gitVersion": "v1.31.4", "gitCommit": "fixture",
                    "gitTreeState": "clean", "buildDate": "2026-11-13T00:00:00Z",
                    "goVersion": "go1.24", "compiler": "gc", "platform": "linux/amd64"}
        elif path == "/api/v1/namespaces/kube-system":
            body = {"apiVersion": "v1", "kind": "Namespace",
                    "metadata": {"name": "kube-system", "uid": "embedded-fixture-cluster"}}
        else:
            body = {"apiVersion": "v1", "kind": "List",
                    "metadata": {"resourceVersion": "1"}, "items": []}
        self.respond(body)

    def do_POST(self):
        require(self.path == "/apis/authorization.k8s.io/v1/selfsubjectaccessreviews",
                f"Unexpected Kubernetes operation: {self.path}")
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))))
        self.respond({"apiVersion": "authorization.k8s.io/v1", "kind": "SelfSubjectAccessReview",
                      "spec": body["spec"], "status": {"allowed": True}})

    def respond(self, body):
        data = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, fmt, *args):
        with self.server.evidence_log.open("a") as log:
            log.write(fmt % args + "\n")


@contextlib.contextmanager
def kubernetes_fixture(run):
    command(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", str(run / "kube.key"),
             "-out", str(run / "kube.crt"), "-days", "1", "-subj", "/CN=127.0.0.1",
             "-addext", "subjectAltName=IP:127.0.0.1"], run / "certificate.log")
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), KubernetesFixture)
    server.evidence_log = run / "kubernetes-fixture.log"
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(run / "kube.crt", run / "kube.key")
    server.socket = context.wrap_socket(server.socket, server_side=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    certificate = base64.b64encode((run / "kube.crt").read_bytes()).decode()
    kubeconfig = run / "kubeconfig"
    kubeconfig.write_text(f"""apiVersion: v1
kind: Config
clusters:
- name: fixture
  cluster:
    server: https://127.0.0.1:{server.server_port}
    certificate-authority-data: {certificate}
users:
- name: fixture
  user:
    token: isolated-fixture-token
contexts:
- name: fixture
  context:
    cluster: fixture
    user: fixture
current-context: fixture
""")
    try:
        yield kubeconfig
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


def broker_ready(name, port):
    for _ in range(60):
        status = subprocess.check_output(["podman", "inspect", "--format", "{{.State.Status}}", name],
                                         text=True).strip()
        require(status != "exited", "Owned RabbitMQ exited; see retained rabbit.log")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return
        except OSError:
            time.sleep(1)
    raise RuntimeError("Owned RabbitMQ did not become ready")


@contextlib.contextmanager
def rabbit_fixture(run):
    name = f"pole-101-embedded-rabbit-{os.getpid()}"
    username = "proof"
    password = secrets.token_hex(20)
    env = dict(os.environ, RABBITMQ_DEFAULT_USER=username, RABBITMQ_DEFAULT_PASS=password,
               RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS="+S 2:2")
    command(["podman", "run", "-d", "--name", name, "-p", "127.0.0.1::5672",
             "-e", "RABBITMQ_DEFAULT_USER", "-e", "RABBITMQ_DEFAULT_PASS",
             "-e", "RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS", "docker.io/library/rabbitmq:4.1-management-alpine"],
            run / "rabbit-start.log", env)
    try:
        address = subprocess.check_output(["podman", "port", name, "5672/tcp"], text=True).strip()
        port = int(address.rsplit(":", 1)[1])
        broker_ready(name, port)
        yield f"amqp://{username}:{password}@127.0.0.1:{port}/", password
    finally:
        cleanup_failures = []
        actions = [("logs", ["logs", name]), ("inspect", ["inspect", name]),
                   ("stop", ["stop", "--time", "10", name]), ("remove", ["rm", "--volumes", name])]
        for label, action in actions:
            result = subprocess.run(["podman", *action], text=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            (run / f"rabbit-{label}.log").write_text(result.stdout.replace(password, "[redacted]"))
            if result.returncode:
                cleanup_failures.append(label)
        require(not cleanup_failures, f"Owned Rabbit cleanup/diagnostics failed: {cleanup_failures}")


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def runtime_environment(run, kubeconfig, broker):
    # Inherit only process/runtime essentials; no ambient ASP.NET, Aspire, Mongo, auth or startup hooks.
    essentials = ["PATH", "HOME", "DOTNET_ROOT", "DOTNET_ROOT_X64", "LANG", "LC_ALL", "XDG_RUNTIME_DIR"]
    env = {key: os.environ[key] for key in essentials if key in os.environ}
    control, public, internal, silo, gateway = [free_port() for _ in range(5)]
    require(len({control, public, internal, silo, gateway}) == 5, "Distinct listener ports")
    (run / "key.b64").write_text(base64.b64encode(secrets.token_bytes(32)).decode())
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Development", "ASPNETCORE_APPLICATIONNAME": "Pole.Server",
        "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES": "Pole.EmbeddedRestart",
        "ASPNETCORE_URLS": f"http://127.0.0.1:{control}",
        "Pole__Profile": "Embedded", "Database__FilePath": str(run / "pole.sqlite"),
        "Proof__ControlUrl": f"http://127.0.0.1:{control}", "POLE_EMBEDDED_EVIDENCE": str(run),
        "ConnectionStrings__pole-rabbitmq": broker,
        "services__pole-keycloak__http__0": "http://127.0.0.1:1",
        "EnvelopeEncryption__LocalKeyFile__Keys__0__Path": str(run / "key.b64"),
        "Functions__Gateway__ControlPort": str(control), "Functions__Gateway__PublicPort": str(public),
        "Functions__Gateway__InternalPort": str(internal),
        "Functions__Orleans__ClusterId": f"embedded-{os.getpid()}",
        "Functions__Orleans__SiloPort": str(silo), "Functions__Orleans__GatewayPort": str(gateway),
        "DeploymentTargets__Bootstrap__KubeconfigPath": str(kubeconfig),
        "DeploymentTargets__Bootstrap__Mode": "Kubeconfig", "Logging__LogLevel__Default": "Information",
    })
    visible = {key: value for key, value in env.items() if key.startswith(("Pole__", "Database__", "Functions__", "ASPNETCORE_"))}
    write_json(run / "runtime-settings.json", visible)
    return env, control


def stop_process(process):
    if process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=30)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()
        raise


def observed_host(run, output, env, phase, password, dll_digest):
    log_path = run / f"process-{phase}.log"
    phase_env = dict(env, POLE_EMBEDDED_PHASE=phase)
    args = ["dotnet", "exec", "--depsfile", str(output / "Pole.EmbeddedRestart.deps.json"),
            str(output / "Pole.Server.dll")]
    with log_path.open("w") as log:
        process = subprocess.Popen(args, cwd=ROOT / "src/api/Pole.Server", env=phase_env,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            process.wait(timeout=180)
        finally:
            stop_process(process)
            log_path.write_text(log_path.read_text().replace(password, "[redacted]"))
    evidence = run / f"phase-{phase}.json"
    require(process.returncode == 0 and evidence.exists(),
            f"Production process {phase} failed; inspect {log_path}")
    data = json.loads(evidence.read_text())
    require(data["processId"] == process.pid, "Observed actual production process identity")
    require(data["skryniaDllSha256"].lower() == dll_digest, "Child runtime DLL SHA mismatch")
    return process.pid


def wait_for_http_ready(process, port):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        require(process.poll() is None, "Published production entrypoint exited before ready")
        connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
        try:
            connection.request("GET", "/health")
            response = connection.getresponse()
            response.read()
            if response.status == 200:
                return
        except OSError:
            pass
        finally:
            connection.close()
        time.sleep(.2)
    raise RuntimeError("Published production readiness timeout")


def published_host(run, published, output, env, control, password):
    for filename in ["Skrynia.dll", "Pole.Server.dll"]:
        digest = hashlib.sha256((output / filename).read_bytes()).hexdigest()
        verify_digest(published / filename, digest)
    deps = json.loads((published / "Pole.Server.deps.json").read_text())
    require(not any(name.startswith("Pole.EmbeddedRestart/") for name in deps["libraries"]),
            "Published production graph must not contain the test observer")
    plain_env = {key: value for key, value in env.items()
                 if not key.startswith("POLE_EMBEDDED_") and key != "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"}
    log_path = run / "published-process.log"
    with log_path.open("w") as log:
        process = subprocess.Popen(["dotnet", "Pole.Server.dll"], cwd=published, env=plain_env,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            wait_for_http_ready(process, control)
            write_json(run / "published-ready.json", {"pid": process.pid, "httpStatus": 200, "observer": False,
                       "contentRoot": str(published), "command": "dotnet Pole.Server.dll"})
        finally:
            stop_process(process)
            log_path.write_text(log_path.read_text().replace(password, "[redacted]"))
    require(process.returncode == 0, f"Published process exit {process.returncode}; inspect {log_path}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--feed", type=pathlib.Path, default=BUNDLED_FEED)
    parser.add_argument("--artifacts", type=pathlib.Path, default=ROOT / "bin/embedded-restart")
    parser.add_argument("--published", type=pathlib.Path, help="Also start the published server without observer.")
    args = parser.parse_args()
    os.umask(0o077)
    artifacts = args.artifacts.resolve()
    run = artifacts / (time.strftime("run-%Y%m%dT%H%M%SZ", time.gmtime()) + f"-{os.getpid()}")
    run.mkdir(parents=True)
    print(f"Embedded restart artifacts: {run}", flush=True)
    output, digest = build_observer(run, args.feed.resolve(), artifacts / "package-cache")
    with kubernetes_fixture(run) as kubeconfig, rabbit_fixture(run) as (broker, password):
        env, control = runtime_environment(run, kubeconfig, broker)
        pids = [observed_host(run, output, env, phase, password, digest) for phase in ["1", "2"]]
        require(pids[0] != pids[1], "Restart requires different process IDs")
        if args.published:
            published_host(run, args.published.resolve(), output, env, control, password)
        with sqlite3.connect(run / "pole.sqlite") as database:
            integrity = database.execute("PRAGMA quick_check").fetchone()[0]
            require(integrity == "ok", f"SQLite integrity check failed: {integrity}")
        write_json(run / "result.json", {"passed": True, "pids": pids, "noMongoUri": True,
                   "packageSha256": SHA256, "skryniaDllSha256": digest, "sqliteQuickCheck": integrity})
    print("PASS: production entrypoint restart, Functions durable continuation, Hangfire exactly once, no MongoDB URI/server.", flush=True)


if __name__ == "__main__":
    main()
