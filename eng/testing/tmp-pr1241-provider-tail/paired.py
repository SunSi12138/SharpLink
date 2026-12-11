import argparse
import json
import pathlib
import subprocess

def recv(p, prefix):
    while (line := p.stdout.readline()):
        if line.startswith(prefix):
            return line.removeprefix(prefix).strip()
    raise RuntimeError(f"peer failed before {prefix}: {p.poll()}")
def send(p, command):
    p.stdin.write(command+"\n")
    p.stdin.flush()

parser=argparse.ArgumentParser()
parser.add_argument("A")
parser.add_argument("B")
parser.add_argument("--probe", action="store_true")
parser.add_argument("--output", required=True, type=pathlib.Path)
args=parser.parse_args()
args.output.mkdir(parents=True,exist_ok=True)
for label in (["probeB"] if args.probe else ["A0","B0","B1","A2"]):
    arms = {"A":args.A, "B":args.B}
    dll = args.B if args.probe else arms[label[0]]
    peers=[]
    def start(*more):
        p=subprocess.Popen(["dotnet",dll,"--privately-awaited-provider-tail",*more],
                           text=True,stdin=subprocess.PIPE,stdout=subprocess.PIPE,bufsize=1)
        peers.append(p)
        return p
    try:
        s=start("server")
        c=start("client",recv(s,"TAIL_PORT "),("4096" if args.probe else "8192"))
        recv(c,"TAIL_READY")
        send(s,"start"); recv(s,"TAIL_START")
        send(c,"start"); cr=json.loads(recv(c,"TAIL_RESULT "))
        send(s,"stop"); sr=json.loads(recv(s,"TAIL_RESULT "))
        send(c,"exit")
        assert c.wait(timeout=20)==s.wait(timeout=20)==0
        count=cr["Count"]
        row={"shape":label,"server":sr,"client":cr,"serverBperRPC":sr["Allocated"]/count,"clientBperRPC":cr["Allocated"]/count}
        print(json.dumps(row),flush=True)
        (args.output/(label+".json")).write_text(json.dumps(row,indent=2)+"\n")
        assert sr["Entered"]==sr["Created"]==sr["Began"]==sr["Ended"]==sr["Handled"]==count
        assert sr["Pending"] >= count*.995, row
        assert sr["Hits"] == (count if args.probe else 0), row
    finally:
        for p in reversed(peers):
            if p.poll() is None:
                p.kill()
                p.wait()
