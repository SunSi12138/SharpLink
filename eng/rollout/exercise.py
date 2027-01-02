"""Drive the two TCP pairs and reconcile caller results with both receiver journals."""

import asyncio
from itertools import count
import json
import re


def require(condition, message):
    if not condition:
        raise ValueError(message)


async def request(process, command):
    if command:
        process.stdin.write((command + "\n").encode())
        await process.stdin.drain()
    line = await asyncio.wait_for(process.stdout.readline(), timeout=25)
    if not line:
        # Report exception types without echoing messages, paths or handshake data.
        error = (await asyncio.wait_for(process.stderr.read(), timeout=5)).decode(errors="replace")
        types = sorted(set(re.findall(r"\b[A-Za-z]+Exception\b", error)))
        raise ValueError(f"Worker {process.pid} exited during {command or 'startup'} {types}")
    return json.loads(line)


async def exercise(root, framework, env, events, recover):
    processes = []
    identifiers = count(1)
    seen = set()
    roles = ("server", "client")

    class Pair:
        def __init__(self, group):
            self.group = group
            self.workers = {}
            self.expected = {role: [] for role in roles}
            self.sessions = {}
            self.expected_closed = 0

        def record(self, event, **data):
            events.append({"group": self.group, "event": event, **data})

        async def start(self):
            self.ports = []
            for role in roles:
                argv = ["dotnet", "Host.dll", *map(str, self.ports)]
                worker = await asyncio.create_subprocess_exec(
                    *argv, cwd=root / self.group, env=env, stdin=asyncio.subprocess.PIPE,
                    stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
                processes.append(worker)
                self.workers[role] = worker
                self.record("start", role=role, pid=worker.pid, argv=argv)
                ready = await request(worker, "")
                require(ready["Group"] == self.group and ready["runtime"] == framework, "Wrong worker identity")
                if role == "server":
                    self.ports = ready["ports"]
                    require(len(self.ports) == len(set(self.ports)) == 2 and
                            all(type(p) is int and 0 < p <= 65535 for p in self.ports), "Wrong TCP ports")
                else:
                    require(ready["ports"] == [], "Unexpected client listener")
            await self.snapshot()

        async def snapshot(self):
            self.expected_closed += 1 if self.sessions else 2
            for role, worker in self.workers.items():
                current = await request(worker, "sessions")
                require(current.keys() == {"east", "west"}, "Invalid tenant set")
                for tenant, session in current.items():
                    require(re.fullmatch("[a-f0-9]{32}", session), "Invalid session ID")
                    if role in self.sessions and tenant == "west":
                        require(self.sessions[role][tenant] == session, "Unrelated session was replaced")
                    else:
                        require(session not in seen, "Physical session was reused")
                        seen.add(session)
                self.sessions[role] = current
                self.record("sessions", role=role, **current)

        async def traffic(self, tenants=("east", "west")):
            for tenant in tenants:
                for sender, receiver in (("client", "server"), ("server", "client")):
                    number = next(identifiers)
                    session = self.sessions[receiver][tenant]
                    expected = f"{self.group}/{number}/peer/{tenant}/{session}"
                    result = await request(self.workers[sender], f"call {tenant} {number}")
                    require(result == expected, f"Misdirected request {number}")
                    self.expected[receiver].append(expected)
                    self.record("call", sender=sender, tenant=tenant, id=number, result=result)

        async def reject(self, reason):
            for role, worker in self.workers.items():
                number = next(identifiers)
                outcome = await request(worker, f"{reason} {number}")
                require(outcome == "unavailable", f"Unexpected delivery {number}")
                self.record(reason, sender=role, tenant="east", id=number, result=outcome)

        async def reconnect(self):
            client = self.workers["client"]
            require(await request(client, "drop") == "closed", "Disconnect failed")
            await self.reject("missing")
            await self.traffic(("west",))
            require(await request(client, "reconnect") == "connected", "Reconnect failed")
            await self.snapshot()
            await self.reject("stale")
            await self.traffic()

        async def stop(self):
            for role in ("client", "server"):
                worker = self.workers[role]
                result = await request(worker, "stop")
                extra, _ = await asyncio.wait_for(worker.communicate(), timeout=20)
                require(worker.returncode == 0 and not extra, "Unclean process exit")
                draining = result["draining"]
                require(type(draining) is int and 0 <= draining <= len(self.sessions[role]), "Invalid drain count")
                expected = dict(closed=self.expected_closed, entries=self.expected[role], draining=draining,
                                state="Stopped", active=0, queued=0, partitions=0, dropped=0, sessions=0, open=0)
                require(result == expected and all(type(result[k]) is type(v) for k, v in expected.items()),
                        f"Unexpected journal or drain for {role}")
                self.record("stop", role=role, exitCode=worker.returncode, **result)

    async def deploy(group, other=None):
        pair = Pair(group)
        await pair.start()
        if other is not None:
            require(set(other.ports).isdisjoint(pair.ports), "Deployments share an endpoint")
            require(all(p.returncode is None for p in other.workers.values()), "Previous pair exited before switch")
        pair.record("switch")
        await pair.traffic()
        return pair

    try:
        original = await deploy("A")
        candidate = await deploy("B", original)
        await original.stop()
        await candidate.reconnect()
        recover()
        events.append({"group": "A", "event": "restore"})
        restored = await deploy("A", candidate)
        await candidate.stop()
        await restored.reconnect()
        await restored.stop()
    finally:
        for worker in processes:
            if worker.returncode is None:
                try:
                    worker.kill()
                except ProcessLookupError:
                    pass
                await worker.wait()
