import json
import subprocess
import sys

dll = sys.argv[1]
def recv(proc, prefix):
    while (line := proc.stdout.readline()):
        if line.startswith(prefix):
            return line.removeprefix(prefix).strip()
        print(line, end="", flush=True)
    raise RuntimeError(f"process exited waiting for {prefix}: {proc.poll()}")
def send(proc, value):
    proc.stdin.write(value+"\n")
    proc.stdin.flush()
for sampling in ("full", "propagation"):
    peers = []
    def start(*args):
        p = subprocess.Popen(["dotnet", dll, "--standalone-pr1228", *args], text=True,
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, bufsize=1)
        peers.append(p)
        return p
    try:
        server = start("server", sampling)
        client = start("client", recv(server, "PROBE_PORT "))
        assert recv(client, "PROBE_CLIENT_SUCCESS ") == "512"
        send(server, "stop")
        row = json.loads(recv(server, "PROBE_RESULT "))
        print(json.dumps(row), flush=True)
        assert row['requested'] == sampling and not row['preexistingListener']
        assert row['actualMatching'] == row['total'] == 512 and row['invalid'] == 0
        if sampling == "full":
            assert row['hits'] >= 510 and row['hits'] <= 512, row
        else:
            assert row['hits'] == 0, row
        send(client, "exit")
        assert server.wait(timeout=15) == client.wait(timeout=15) == 0
    finally:
        for p in reversed(peers):
            if p.poll() is None:
                p.kill()
                p.wait()
