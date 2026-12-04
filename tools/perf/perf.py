#!/usr/bin/env python3
"""Resource benchmark helper for flextimed (tools/perf).  Run with python3 -I.

run.sh builds the daemon and starts the fake API, then calls:

  perf.py gen      <home>                       synthetic history, fake token, computer id
  perf.py measure  <home> <binary> <out.json>   every measurement step, raw JSON out
  perf.py compare  <a.json> <b.json>            Markdown table of the two, with deltas
  perf.py table    <result.json>                Markdown table of one result
  perf.py record   <result.json> <RESULTS.md>   prepend a section for it to the log

Only the standard library.  Every flextimed process runs under
sandbox-exec with a profile that denies the real Flextime folder,
~/.local and any network but loopback (see profile()), with HOME and
CFFIXED_USER_HOME pointing at the fake home: .NET on macOS finds
Application Support through CFFIXED_USER_HOME, not HOME.
"""

import argparse
import base64
import ctypes
import datetime as dt
import json
import os
import platform
import random
import re
import select
import shutil
import signal
import statistics
import subprocess
import sys
import threading
import time
from zoneinfo import ZoneInfo

REAL_HOME = os.path.expanduser("~")

# ---------------------------------------------------------------- protobuf


def varint(n):
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def field_varint(number, value):
    return varint(number << 3) + varint(value) if value else b""


def field_bytes(number, data):
    return varint(number << 3 | 2) + varint(len(data)) + data


def measurement(timestamp, kind, idle):
    # measurement.proto: timestamp = 1, kind = 2, idle = 3.
    return field_varint(1, timestamp) + field_varint(2, kind) + field_varint(3, idle)


def place(timestamp, router, flags=0, hint=""):
    # timestamp = 1, router = 2, flags = 3, hint = 4.
    body = field_varint(1, timestamp) + field_varint(2, router) + field_varint(3, flags)
    if hint:
        body += field_bytes(4, hint.encode())
    return body


def measurements_file(zone, items, places):
    # Measurements: interval = 1, zone = 2, measurements = 3, places = 4.
    body = field_varint(1, 60) + field_bytes(2, zone.encode())
    for m in items:
        body += field_bytes(3, m)
    for p in places:
        body += field_bytes(4, p)
    return body


# --------------------------------------------------------------- generator

START, MEASUREMENT = 2, 1
OFFICE = 0x1A2B3C4D5E6F  # 48-bit client hashes, as listen writes them
HOME = 0x0F1E2D3C4B5A
COMPUTER_ID = "be0c4b3e5f0a1d27"
STOCKHOLM = "Europe/Stockholm"
LONDON = "Europe/London"


def data_dir(home):
    return os.path.join(home, "Library", "Application Support", "Flextime")


def gen(args):
    """About 690 days ending today, 4,700 files like the real history:
    weekday hours with a lunch gap, some evenings and weekends, two holidays, a
    trip in another zone, and places for the last 50 days."""
    home = os.path.abspath(args.home)
    guard_home(home)
    root = data_dir(home)
    folder = os.path.join(root, "measurements")
    if os.path.exists(root):
        shutil.rmtree(root)
    os.makedirs(folder, mode=0o700)

    rng = random.Random(args.seed)
    today = dt.date.today()
    now = dt.datetime.now(dt.timezone.utc)
    first = today - dt.timedelta(days=args.days - 1)
    places_from = today - dt.timedelta(days=50)
    trip = {today - dt.timedelta(days=120 + i) for i in range(3)}
    holidays = {today - dt.timedelta(days=150 + i) for i in range(21)} | {
        today - dt.timedelta(days=340 + i) for i in range(9)}

    files = {}
    total = 0

    def write_day(day, sessions, zone, place_points):
        """sessions: list of (start minute, end minute) in local time."""
        nonlocal total
        tz = ZoneInfo(zone)
        stamps = []
        for start, end in sessions:
            for minute in range(start, end):
                if rng.random() < 0.88:  # some idle minutes in between
                    local = dt.datetime.combine(day, dt.time(minute // 60, minute % 60), tz)
                    stamps.append(int(local.timestamp()) + rng.randrange(0, 3))
        stamps = [s for s in stamps if s < now.timestamp() - 60]
        if not stamps:
            return
        # Hourly files, named by the UTC time of their first write.
        chunk_start = None
        chunk = []

        def flush():
            nonlocal total
            if not chunk:
                return
            name = dt.datetime.fromtimestamp(chunk[0][0], dt.timezone.utc).strftime("%Y-%m-%dT%H%M%S") + ".bin"
            # A file starts with the place in effect, and holds every change in it.
            in_file = [p for p in place_points if p[0] <= chunk[-1][0]]
            effective = [p for p in in_file if p[0] <= chunk[0][0]][-1:] + [p for p in in_file if p[0] > chunk[0][0]]
            seen = set()
            encoded = []
            for ts, router in effective:
                hint = "omegapoint.se" if router == OFFICE and router not in seen else ""
                seen.add(router)
                encoded.append(place(ts, router, 0, hint))
            files[name] = measurements_file(zone, [measurement(*m) for m in chunk], encoded)
            total += len(chunk)

        for i, ts in enumerate(stamps):
            if chunk_start is None or ts >= chunk_start + 3600:
                flush()
                chunk = []
                chunk_start = ts
            chunk.append((ts, START if i == 0 else MEASUREMENT, rng.randrange(0, 50)))
        flush()

    day = first
    while day <= today:
        weekday = day.weekday()
        zone = LONDON if day in trip else STOCKHOLM
        sessions = []
        if day in holidays:
            pass
        elif weekday < 5:
            start = rng.randrange(7 * 60, 8 * 60 + 30)
            lunch = rng.randrange(11 * 60 + 15, 11 * 60 + 50)
            back = lunch + rng.randrange(30, 55)
            end = rng.randrange(16 * 60, 17 * 60 + 45)
            sessions = [(start, lunch), (back, end)]
            if rng.random() < 0.3:
                evening = rng.randrange(19 * 60 + 30, 21 * 60)
                sessions.append((evening, evening + rng.randrange(30, 100)))
        elif rng.random() < 0.2:
            start = rng.randrange(9 * 60, 15 * 60)
            sessions = [(start, start + rng.randrange(40, 150))]

        if day == today:
            # Today runs up to a minute ago, so there is a newest file for
            # the one-new-minute step to append to.
            local_now = now.astimezone(ZoneInfo(zone))
            minute_now = local_now.hour * 60 + local_now.minute
            sessions = [(max(0, minute_now - 45), minute_now)]

        place_points = []
        if day >= places_from and sessions:
            tz = ZoneInfo(zone)
            arrive = int(dt.datetime.combine(day, dt.time(sessions[0][0] // 60, sessions[0][0] % 60), tz).timestamp()) - 30
            office = weekday in (1, 3)
            place_points.append((arrive, OFFICE if office else HOME))
            if weekday == 3 and len(sessions) > 1:
                # Thursdays: home after lunch, a change in the middle of a day.
                change = int(dt.datetime.combine(day, dt.time(sessions[1][0] // 60, sessions[1][0] % 60), tz).timestamp()) - 30
                place_points.append((change, HOME))
        write_day(day, sessions, zone, place_points)
        day += dt.timedelta(days=1)

    size = 0
    for name, data in files.items():
        path = os.path.join(folder, name)
        with open(path, "wb") as f:
            f.write(data)
        os.chmod(path, 0o600)
        size += len(data)

    write_private(os.path.join(root, "computer.txt"), f"{COMPUTER_ID}\nbench-host")
    # A fake sign-in that never needs a refresh, so no request goes to
    # Entra.  An unsigned JWT with an object id, which listen reads to key
    # routers; the fake API takes the whole token as the user.
    write_private(os.path.join(root, "user"), f"{fake_token()}\n2099-12-31T00:00:00.0000000+00:00\nbench-refresh\n")
    on = dt.datetime.combine(places_from, dt.time(9), ZoneInfo(STOCKHOLM)).isoformat()
    write_private(os.path.join(root, "location.txt"), f"on\n{on}\n")

    info = {"days": args.days, "files": len(files), "measurements": total, "bytes": size, "seed": args.seed}
    with open(os.path.join(home, "history.json"), "w") as f:
        json.dump(info, f)
    print(json.dumps(info))


def fake_token():
    def part(obj):
        return base64.urlsafe_b64encode(json.dumps(obj, separators=(",", ":")).encode()).rstrip(b"=").decode()

    return ".".join([part({"alg": "none", "typ": "JWT"}),
                     part({"oid": "00000000-0000-4000-8000-00000000be0c", "exp": 4102444800}),
                     "YmVuY2g"])


def write_private(path, text):
    with open(path, "w") as f:
        f.write(text)
    os.chmod(path, 0o600)


def read_varint(data, i):
    value = shift = 0
    while True:
        b = data[i]
        i += 1
        value |= (b & 0x7F) << shift
        shift += 7
        if b < 0x80:
            return value, i


def fields(data):
    """(number, value) of each field; bytes for length-delimited ones."""
    i = 0
    while i < len(data):
        key, i = read_varint(data, i)
        number, wire = key >> 3, key & 7
        if wire == 0:
            value, i = read_varint(data, i)
        elif wire == 2:
            length, i = read_varint(data, i)
            value, i = data[i:i + length], i + length
        else:
            raise ValueError(f"wire type {wire}")
        yield number, value


def read_measurements(data):
    """(timestamp, kind, idle) of each measurement in a file."""
    for number, value in fields(data):
        if number == 3:
            m = dict(fields(value))
            yield m.get(1, 0), m.get(2, 0), m.get(3, 0)


def append_minute(home):
    """One more measurement at the end of the newest file.  A protobuf
    message may be extended by appending fields, so this is what a
    rewrite by listen would give."""
    folder = os.path.join(data_dir(home), "measurements")
    newest = max(f for f in os.listdir(folder) if f.endswith(".bin"))
    path = os.path.join(folder, newest)
    with open(path, "rb") as f:
        data = f.read()
    # The last timestamp written: the stamps only grow, so one past both
    # it and now keeps every appended minute distinct.
    last = max((m[0] for m in read_measurements(data)), default=0)
    ts = max(int(time.time()), last + 1)
    with open(path, "ab") as f:
        f.write(field_bytes(3, measurement(ts, MEASUREMENT, 3)))


# ------------------------------------------------------------- process info

_libc = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)

_RU_FIELDS = [
    "user_time", "system_time", "pkg_idle_wkups", "interrupt_wkups", "pageins", "wired_size",
    "resident_size", "phys_footprint", "proc_start_abstime", "proc_exit_abstime", "child_user_time",
    "child_system_time", "child_pkg_idle_wkups", "child_interrupt_wkups", "child_pageins",
    "child_elapsed_abstime", "diskio_bytesread", "diskio_byteswritten", "cpu_time_qos_default",
    "cpu_time_qos_maintenance", "cpu_time_qos_background", "cpu_time_qos_utility",
    "cpu_time_qos_legacy", "cpu_time_qos_user_initiated", "cpu_time_qos_user_interactive",
    "billed_system_time", "serviced_system_time", "logical_writes", "lifetime_max_phys_footprint",
    "instructions", "cycles", "billed_energy", "serviced_energy", "interval_max_phys_footprint",
    "runnable_time",
]


class _RusageV4(ctypes.Structure):
    _fields_ = [("uuid", ctypes.c_uint8 * 16)] + [(f, ctypes.c_uint64) for f in _RU_FIELDS]


class _Timebase(ctypes.Structure):
    _fields_ = [("numer", ctypes.c_uint32), ("denom", ctypes.c_uint32)]


_tb = _Timebase()
_libc.mach_timebase_info(ctypes.byref(_tb))


def rusage(pid):
    """proc_pid_rusage(RUSAGE_INFO_V4): CPU times (mach ticks, made ns),
    wakeups, footprint, instructions.  Works on a zombie too."""
    r = _RusageV4()
    if _libc.proc_pid_rusage(pid, 4, ctypes.byref(r)) != 0:
        raise OSError(ctypes.get_errno(), f"proc_pid_rusage({pid})")
    d = {f: getattr(r, f) for f in _RU_FIELDS}
    for f in ("user_time", "system_time"):
        d[f] = d[f] * _tb.numer // _tb.denom
    return d


def threads(pid):
    out = subprocess.run(["ps", "-M", "-p", str(pid)], capture_output=True, text=True).stdout
    return max(0, len(out.splitlines()) - 1)


def open_files(pid):
    out = subprocess.run(["lsof", "-n", "-P", "-p", str(pid)], capture_output=True, text=True).stdout
    rows = out.splitlines()[1:]
    fds = [r for r in rows if re.match(r"\S+\s+\d+\s+\S+\s+\d+", r)]
    fields = [r.split() for r in fds]
    return {
        "fds": len(fds),
        "pipes": sum(1 for f in fields if len(f) > 4 and f[4] in ("PIPE", "FIFO")),
        "kqueues": sum(1 for f in fields if len(f) > 4 and f[4] == "KQUEUE"),
        "root_dir_open": sum(1 for r in rows if r.split()[-1] == "/" and " DIR " in r and " cwd " not in r),
        "inet": sum(1 for f in fields if len(f) > 4 and f[4] in ("IPv4", "IPv6")),
        "lines": rows,
    }


# ------------------------------------------------------------- the sandbox


def profile(path):
    """Everything allowed but the real data, the installed binaries, the
    launchd agents and the network.  Loopback is the fake API.  UDP to
    port 53 is only connected, never sent to: the place probe connects a
    datagram socket to a public address to learn which interface routes
    to the internet, and without it every place reads as unknown, which
    is not what listen does on a real machine.  The probe's datagram to
    the router (port 9, sent only when configd lacks its hardware
    address) stays denied."""
    real = os.path.join(REAL_HOME, "Library", "Application Support", "Flextime")
    with open(path, "w") as f:
        f.write(f"""(version 1)
(allow default)
(deny file-read* file-write* (subpath "{real}"))
(deny file-read* file-write* (subpath "{os.path.join(REAL_HOME, '.local')}"))
(deny file-write* (subpath "{os.path.join(REAL_HOME, 'Library', 'LaunchAgents')}"))
(deny network-outbound (remote ip "*:*"))
(allow network-outbound (remote ip "localhost:*"))
(allow network-outbound (remote udp "*:53"))
""")


def guard_home(home):
    real = os.path.realpath(REAL_HOME)
    fake = os.path.realpath(home)
    if fake == real or real.startswith(fake + os.sep) or fake == os.sep:
        sys.exit(f"refusing: fake home {home} is or holds the real home")


class Runner:
    def __init__(self, home, binary, api, sandbox, extra_env=()):
        guard_home(home)
        if not re.match(r"^http://(127\.0\.0\.1|localhost|\[::1\]):\d+/?$", api or ""):
            sys.exit(f"refusing: API {api!r} is not a loopback http URI")
        self.home = home
        self.binary = binary
        self.sandbox = sandbox
        self.env = {
            "PATH": "/usr/bin:/bin:/usr/sbin:/sbin",
            "HOME": home,
            "CFFIXED_USER_HOME": home,
            "FLEXTIME_API_URI": api,
            "TMPDIR": os.environ.get("TMPDIR", "/tmp"),
            "LANG": "en_US.UTF-8",
        }
        for pair in extra_env:
            key, _, val = pair.partition("=")
            if key in ("HOME", "CFFIXED_USER_HOME", "FLEXTIME_API_URI"):
                sys.exit(f"refusing: --env may not set {key}")
            self.env[key] = val

    def argv(self, args):
        return ["/usr/bin/sandbox-exec", "-f", self.sandbox, self.binary, *args]

    def run(self, args, log):
        """One process from start to exit: wall time, and its rusage read
        from the zombie before it is reaped."""
        start = time.perf_counter()
        # launchd starts the agents in /, and the host's content root is
        # the working directory, so the same here.
        p = subprocess.Popen(self.argv(args), cwd="/", env=self.env, stdout=log, stderr=log)
        # Told of the exit by kqueue, which leaves the zombie unreaped
        # for proc_pid_rusage.
        kq = select.kqueue()
        try:
            event = select.kevent(p.pid, select.KQ_FILTER_PROC, select.KQ_EV_ADD | select.KQ_EV_ONESHOT,
                                  select.KQ_NOTE_EXIT)
            kq.control([event], 1, None)
        finally:
            kq.close()
        wall = time.perf_counter() - start
        r = rusage(p.pid)
        _, status, ru = os.wait4(p.pid, 0)
        p.returncode = os.waitstatus_to_exitcode(status)
        return {
            "exit": p.returncode,
            "wall_ms": wall * 1000,
            "cpu_ms": (ru.ru_utime + ru.ru_stime) * 1000,
            "user_ms": ru.ru_utime * 1000,
            "sys_ms": ru.ru_stime * 1000,
            "peak_footprint_mb": r["lifetime_max_phys_footprint"] / 2**20,
            "max_rss_mb": ru.ru_maxrss / 2**20,
            "instructions_m": r["instructions"] / 1e6,
            "pkg_idle_wakeups": r["pkg_idle_wkups"],
            "interrupt_wakeups": r["interrupt_wkups"],
            "disk_read_kb": r["diskio_bytesread"] / 1024,
        }

    def start(self, args, log):
        return subprocess.Popen(self.argv(args), cwd="/", env=self.env, stdout=log, stderr=log)


# -------------------------------------------------------------- statistics


def p90(values):
    if len(values) < 2:
        return values[0]
    return statistics.quantiles(values, n=10, method="inclusive")[8]


def summarize(runs, keys):
    out = {}
    for k in keys:
        values = [r[k] for r in runs if k in r]
        if values:
            out[k] = {
                "median": statistics.median(values),
                "p90": p90(values),
                "min": min(values),
                "max": max(values),
            }
    return out


class Requests:
    """The fake API's request log, one JSON line per request."""

    def __init__(self, path):
        self.path = path

    def lines(self):
        try:
            with open(self.path) as f:
                return [json.loads(line) for line in f if line.strip()]
        except FileNotFoundError:
            return []

    def since(self, count):
        # The host writes a request at most 50 ms after it finishes.
        time.sleep(0.25)
        return self.lines()[count:]


def route(req):
    path = req["path"].replace(COMPUTER_ID, "{id}")
    query = re.sub(r"since=[\d-]+", "since=…", req.get("query") or "")
    return f"{req['method']} {path}{query}"


# --------------------------------------------------------------- the steps

SYNC_KEYS = ["cpu_ms", "wall_ms", "peak_footprint_mb", "instructions_m", "requests", "disk_read_kb",
             "user_ms", "sys_ms"]
LISTEN_KEYS = ["cpu_s_per_hour", "pkg_idle_wakeups_per_min", "interrupt_wakeups_per_min",
               "instructions_m_per_min", "footprint_mb", "threads", "fds", "pipes", "root_dir_open"]


def sync_runs(runner, requests, n, log, before=None):
    runs = []
    for i in range(n):
        if before:
            before()
        count = len(requests.lines())
        r = runner.run(["sync", "--once"], log)
        reqs = requests.since(count)
        r["requests"] = len(reqs)
        r["routes"] = sorted(route(q) for q in reqs)
        r["statuses"] = sorted({q["status"] for q in reqs})
        runs.append(r)
        print(f"  sync {i + 1}/{n}: cpu {r['cpu_ms']:.0f} ms, wall {r['wall_ms']:.0f} ms, "
              f"{r['peak_footprint_mb']:.1f} MB, {r['requests']} requests, exit {r['exit']}", flush=True)
    return runs


def route_counts(runs):
    """Per route, the median count per run."""
    names = sorted({x for r in runs for x in r["routes"]})
    return {n: statistics.median([r["routes"].count(n) for r in runs]) for n in names}


def churn(folder, count, seconds, stop):
    """Writes count small files spread over seconds, in batches."""
    os.makedirs(folder, exist_ok=True)
    batches = max(1, int(seconds * 4))
    per = max(1, count // batches)
    written = 0
    start = time.monotonic()
    for b in range(batches):
        if stop.is_set():
            break
        sub = os.path.join(folder, f"{b:04d}")
        os.makedirs(sub, exist_ok=True)
        for i in range(per):
            with open(os.path.join(sub, f"{i}.txt"), "w") as f:
                f.write("x" * 64)
            written += 1
        target = start + (b + 1) * seconds / batches
        delay = target - time.monotonic()
        if delay > 0:
            stop.wait(delay)
    return written


def listen_window(pid, seconds, during=None):
    r0 = rusage(pid)
    t0 = time.monotonic()
    result = {}
    if during:
        stop = threading.Event()
        box = {}
        worker = threading.Thread(target=lambda: box.setdefault("written", during(seconds, stop)))
        worker.start()
        time.sleep(seconds)
        stop.set()
        worker.join()
        result["files_written"] = box.get("written", 0)
    else:
        time.sleep(seconds)
    r1 = rusage(pid)
    elapsed = time.monotonic() - t0
    files = open_files(pid)
    cpu_ns = (r1["user_time"] + r1["system_time"]) - (r0["user_time"] + r0["system_time"])
    result.update({
        "seconds": elapsed,
        "cpu_ms": cpu_ns / 1e6,
        "cpu_s_per_hour": cpu_ns / 1e9 * 3600 / elapsed,
        "pkg_idle_wakeups_per_min": (r1["pkg_idle_wkups"] - r0["pkg_idle_wkups"]) * 60 / elapsed,
        "interrupt_wakeups_per_min": (r1["interrupt_wkups"] - r0["interrupt_wkups"]) * 60 / elapsed,
        "instructions_m_per_min": (r1["instructions"] - r0["instructions"]) / 1e6 * 60 / elapsed,
        "footprint_mb": r1["phys_footprint"] / 2**20,
        "peak_footprint_mb": r1["lifetime_max_phys_footprint"] / 2**20,
        "threads": threads(pid),
        "fds": files["fds"],
        "pipes": files["pipes"],
        "kqueues": files["kqueues"],
        "inet_sockets": files["inet"],
        "root_dir_open": files["root_dir_open"],
    })
    return result, files["lines"]


def measure(args):
    home = os.path.abspath(args.home)
    work = os.path.abspath(args.work)
    os.makedirs(work, exist_ok=True)
    sandbox = os.path.join(work, "flextime-perf.sb")
    profile(sandbox)
    runner = Runner(home, os.path.abspath(args.binary), args.api, sandbox, args.env)
    requests = Requests(args.requests)
    log = open(os.path.join(work, "flextimed.log"), "a")
    steps = args.steps.split(",")

    with open(os.path.join(home, "history.json")) as f:
        history = json.load(f)

    result = {"meta": meta(args, history), "steps": {}}
    S = result["steps"]

    def keep():
        with open(args.out, "w") as f:
            json.dump(result, f, indent=1)

    if "startup" in steps:
        for name, cmd in (("startup_version", ["--version"]), ("startup_help", ["--help"])):
            print(f"== {name}", flush=True)
            runner.run(cmd, log)  # untimed, warms the file cache
            runs = [runner.run(cmd, log) for _ in range(args.runs)]
            S[name] = {"runs": runs, "summary": summarize(runs, ["wall_ms", "cpu_ms", "peak_footprint_mb", "instructions_m"])}
            print(f"  median wall {S[name]['summary']['wall_ms']['median']:.1f} ms, "
                  f"{S[name]['summary']['peak_footprint_mb']['median']:.1f} MB", flush=True)
        keep()

    if "sync" in steps:
        print("== first full sync", flush=True)
        state = data_dir(home)
        for stale in ("reconcile.txt",):
            try:
                os.remove(os.path.join(state, stale))
            except FileNotFoundError:
                pass
        first = sync_runs(runner, requests, 1, log)[0]
        S["sync_first"] = {"runs": [first], "route_counts": route_counts([first])}
        # Not counted: the first pass after the full one may still find
        # something to settle (places, say).
        sync_runs(runner, requests, 1, log)

        print(f"== sync no-op x{args.runs}", flush=True)
        runs = sync_runs(runner, requests, args.runs, log)
        S["sync_noop"] = {"runs": runs, "summary": summarize(runs, SYNC_KEYS), "route_counts": route_counts(runs)}
        keep()

        print(f"== sync one new minute x{args.runs}", flush=True)
        runs = sync_runs(runner, requests, args.runs, log, before=lambda: append_minute(home))
        S["sync_new_minute"] = {"runs": runs, "summary": summarize(runs, SYNC_KEYS), "route_counts": route_counts(runs)}
        keep()

    if "listen" in steps:
        idle_runs, churn_runs = [], []
        for i in range(args.listen_runs):
            print(f"== listen {i + 1}/{args.listen_runs}: {args.warmup} s warm-up, "
                  f"{args.listen_seconds} s idle, {args.listen_seconds} s file churn", flush=True)
            count = len(requests.lines())
            p = runner.start(["listen"], log)
            try:
                time.sleep(args.warmup)
                if p.poll() is not None:
                    sys.exit(f"listen exited early with {p.returncode}; see {log.name}")
                idle, lines = listen_window(p.pid, args.listen_seconds)
                folder = os.path.join(work, "churn")
                busy, _ = listen_window(p.pid, args.listen_seconds,
                                        lambda s, stop: churn(folder, args.churn_files, s, stop))
                shutil.rmtree(folder, ignore_errors=True)
            finally:
                p.send_signal(signal.SIGTERM)
                try:
                    p.wait(10)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait()
            idle["requests"] = busy["requests"] = len(requests.since(count))
            idle_runs.append(idle)
            churn_runs.append(busy)
            with open(os.path.join(work, f"listen-lsof-{i + 1}.txt"), "w") as f:
                f.write("\n".join(lines) + "\n")
            print(f"  idle: {idle['cpu_s_per_hour']:.2f} CPU-s/h, {idle['pkg_idle_wakeups_per_min']:.1f} idle + "
                  f"{idle['interrupt_wakeups_per_min']:.1f} interrupt wakeups/min, {idle['footprint_mb']:.1f} MB, "
                  f"{idle['threads']} threads, {idle['fds']} fds", flush=True)
            print(f"  churn: {busy['cpu_s_per_hour']:.2f} CPU-s/h, {busy['interrupt_wakeups_per_min']:.1f} "
                  f"interrupt wakeups/min, {busy['files_written']} files", flush=True)
        S["listen_idle"] = {"runs": idle_runs, "summary": summarize(idle_runs, LISTEN_KEYS)}
        S["listen_churn"] = {"runs": churn_runs, "summary": summarize(churn_runs, LISTEN_KEYS)}
        S["listen_churn"]["cpu_delta_s_per_hour"] = statistics.median(
            b["cpu_s_per_hour"] - a["cpu_s_per_hour"] for a, b in zip(idle_runs, churn_runs))
        keep()

    keep()
    print(f"wrote {args.out}")


def sh(*cmd):
    try:
        return subprocess.run(cmd, capture_output=True, text=True).stdout.strip()
    except OSError:
        return ""


def meta(args, history):
    return {
        "date": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
        "version": args.version,
        "commit": args.commit,
        "dirty": args.dirty == "1",
        "api_commit": args.api_commit,
        "binary_bytes": os.path.getsize(args.binary),
        "machine": {
            "model": sh("sysctl", "-n", "hw.model"),
            "cpu": sh("sysctl", "-n", "machdep.cpu.brand_string"),
            "ncpu": sh("sysctl", "-n", "hw.ncpu"),
            "memory_gb": round(int(sh("sysctl", "-n", "hw.memsize") or 0) / 2**30),
            "os": f"macOS {platform.mac_ver()[0]} ({sh('sw_vers', '-buildVersion')})",
            "load_at_start": sh("sysctl", "-n", "vm.loadavg"),
            "on_battery": "Battery Power" in sh("pmset", "-g", "batt"),
        },
        "settings": {
            "runs": args.runs,
            "listen_runs": args.listen_runs,
            "listen_seconds": args.listen_seconds,
            "warmup_seconds": args.warmup,
            "churn_files": args.churn_files,
            "sandboxed": True,
            "env": args.env,
        },
        "history": history,
    }


# ----------------------------------------------------------------- reports

ROWS = [
    ("startup_version", "wall_ms", "`--version` wall ms", 1),
    ("startup_version", "peak_footprint_mb", "`--version` peak footprint MB", 1),
    ("startup_help", "wall_ms", "`--help` wall ms", 1),
    ("startup_help", "peak_footprint_mb", "`--help` peak footprint MB", 1),
    ("sync_noop", "cpu_ms", "sync no-op CPU ms", 1),
    ("sync_noop", "wall_ms", "sync no-op wall ms", 0),
    ("sync_noop", "peak_footprint_mb", "sync no-op peak footprint MB", 1),
    ("sync_noop", "instructions_m", "sync no-op instructions (M)", 0),
    ("sync_noop", "requests", "sync no-op requests", 0),
    ("sync_new_minute", "cpu_ms", "sync new minute CPU ms", 1),
    ("sync_new_minute", "wall_ms", "sync new minute wall ms", 0),
    ("sync_new_minute", "peak_footprint_mb", "sync new minute peak footprint MB", 1),
    ("sync_new_minute", "instructions_m", "sync new minute instructions (M)", 0),
    ("sync_new_minute", "requests", "sync new minute requests", 0),
    ("listen_idle", "cpu_s_per_hour", "listen idle CPU-s/hour", 2),
    ("listen_idle", "pkg_idle_wakeups_per_min", "listen idle package-idle wakeups/min", 1),
    ("listen_idle", "interrupt_wakeups_per_min", "listen idle interrupt wakeups/min", 1),
    ("listen_idle", "instructions_m_per_min", "listen idle instructions (M)/min", 1),
    ("listen_idle", "footprint_mb", "listen footprint MB", 1),
    ("listen_idle", "threads", "listen threads", 0),
    ("listen_idle", "fds", "listen open fds", 0),
    ("listen_idle", "pipes", "listen pipes", 0),
    ("listen_idle", "root_dir_open", "listen `/` open (not cwd)", 0),
    ("listen_churn", "cpu_s_per_hour", "listen under file churn CPU-s/hour", 2),
    ("listen_churn", "interrupt_wakeups_per_min", "listen under churn interrupt wakeups/min", 1),
]


def fmt(v, digits):
    if v is None:
        return "–"
    return f"{v:,.{digits}f}"


def value(result, step, key):
    s = result["steps"].get(step)
    if not s or key not in s.get("summary", {}):
        return None, None
    return s["summary"][key]["median"], s["summary"][key]["p90"]


def head(result):
    m = result["meta"]
    env = m["settings"].get("env") or []
    return (f"{m['version']} {m['commit'][:7]}{' (dirty)' if m['dirty'] else ''}, "
            f"{m['binary_bytes'] / 2**20:.1f} MiB{''.join(' ' + e for e in env)}")


def table(args):
    r = load(args.result)
    print(render_table(r))


def render_table(r):
    s = r["meta"]["settings"]
    lines = [
        f"Medians (p90 in brackets) of {s['runs']} runs for startup and sync, "
        f"{s['listen_runs']} for listen ({s['listen_seconds']} s windows).",
        "",
        "| Measure | Median | p90 |",
        "| --- | ---: | ---: |",
    ]
    for step, key, label, digits in ROWS:
        med, hi = value(r, step, key)
        if med is not None:
            lines.append(f"| {label} | {fmt(med, digits)} | {fmt(hi, digits)} |")
    churn = r["steps"].get("listen_churn", {}).get("cpu_delta_s_per_hour")
    if churn is not None:
        lines.append(f"| listen CPU-s/hour added by file churn | {fmt(churn, 2)} | |")
    for step in ("sync_noop", "sync_new_minute"):
        counts = r["steps"].get(step, {}).get("route_counts")
        if counts:
            lines += ["", f"Requests per {step.replace('_', ' ')} run:", ""]
            lines += [f"- {n}: {c:g}" for n, c in counts.items()]
    return "\n".join(lines)


def compare(args):
    a, b = load(args.a), load(args.b)
    print(f"A: {head(a)}, {a['meta']['date']}  ")
    print(f"B: {head(b)}, {b['meta']['date']}")
    print()
    print("| Measure | A | B | Δ | Δ % |")
    print("| --- | ---: | ---: | ---: | ---: |")
    print(f"| binary MiB | {a['meta']['binary_bytes'] / 2**20:.2f} | {b['meta']['binary_bytes'] / 2**20:.2f} | "
          f"{(b['meta']['binary_bytes'] - a['meta']['binary_bytes']) / 2**20:+.2f} | "
          f"{pct(a['meta']['binary_bytes'], b['meta']['binary_bytes'])} |")
    for step, key, label, digits in ROWS:
        va, _ = value(a, step, key)
        vb, _ = value(b, step, key)
        if va is None and vb is None:
            continue
        delta = None if va is None or vb is None else vb - va
        print(f"| {label} | {fmt(va, digits)} | {fmt(vb, digits)} | "
              f"{'–' if delta is None else ('+' if delta >= 0 else '') + fmt(delta, digits)} | {pct(va, vb)} |")
    for step in ("sync_noop", "sync_new_minute"):
        ca = a["steps"].get(step, {}).get("route_counts", {})
        cb = b["steps"].get(step, {}).get("route_counts", {})
        names = sorted(set(ca) | set(cb))
        if names:
            print()
            print(f"Requests per {step.replace('_', ' ')} run:")
            print()
            print("| Route | A | B |")
            print("| --- | ---: | ---: |")
            for n in names:
                print(f"| `{n}` | {ca.get(n, 0):g} | {cb.get(n, 0):g} |")


def pct(a, b):
    if a in (None, 0) or b is None:
        return "–"
    return f"{(b - a) / a * 100:+.0f}%"


def load(path):
    with open(path) as f:
        return json.load(f)


def record(args):
    r = load(args.result)
    m = r["meta"]
    mc = m["machine"]
    h = m["history"]
    title = f"## {m['date'][:10]} {m['version']} {m['commit'][:7]}"
    if args.title:
        title += f" — {args.title}"
    section = "\n".join([
        title,
        "",
        f"- Result: `{os.path.relpath(args.result, os.path.dirname(os.path.abspath(args.log)))}`",
        f"- Binary: {m['binary_bytes']:,} bytes; API: flextime-api {m['api_commit'][:7]} (TestApi)",
        f"- Machine: {mc['model']}, {mc['cpu']}, {mc['ncpu']} cores, {mc['memory_gb']} GB, {mc['os']}, "
        f"{'battery' if mc['on_battery'] else 'mains'}; load at start {mc['load_at_start']}",
        *([f"- Environment: {' '.join(m['settings']['env'])}"] if m["settings"].get("env") else []),
        f"- History: {h['days']} days, {h['files']} files, {h['measurements']:,} measurements",
        *([f"- Notes: {args.notes}"] if args.notes else []),
        "",
        render_table(r),
        "",
    ])
    with open(args.log) as f:
        text = f.read()
    marker = "<!-- results: newest first -->"
    if marker not in text:
        sys.exit(f"{args.log} has no '{marker}' line")
    text = text.replace(marker, marker + "\n\n" + section.rstrip() + "\n", 1)
    with open(args.log, "w") as f:
        f.write(text)
    print(f"recorded in {args.log}")


# -------------------------------------------------------------------- main


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="command", required=True)

    g = sub.add_parser("gen")
    g.add_argument("home")
    g.add_argument("--days", type=int, default=690)
    g.add_argument("--seed", type=int, default=20261204)
    g.set_defaults(func=gen)

    m = sub.add_parser("measure")
    m.add_argument("home")
    m.add_argument("binary")
    m.add_argument("out")
    m.add_argument("--api", required=True)
    m.add_argument("--requests", required=True, help="the fake API's request log")
    m.add_argument("--work", required=True)
    m.add_argument("--steps", default="startup,sync,listen")
    m.add_argument("--runs", type=int, default=15)
    m.add_argument("--listen-runs", type=int, default=3)
    m.add_argument("--listen-seconds", type=int, default=180)
    m.add_argument("--warmup", type=int, default=20)
    m.add_argument("--churn-files", type=int, default=20000)
    m.add_argument("--env", action="append", default=[], metavar="KEY=VALUE",
                   help="extra environment for every flextimed process, for variants")
    m.add_argument("--version", default="")
    m.add_argument("--commit", default="")
    m.add_argument("--dirty", default="0")
    m.add_argument("--api-commit", default="")
    m.set_defaults(func=measure)

    c = sub.add_parser("compare")
    c.add_argument("a")
    c.add_argument("b")
    c.set_defaults(func=compare)

    t = sub.add_parser("table")
    t.add_argument("result")
    t.set_defaults(func=table)

    r = sub.add_parser("record")
    r.add_argument("result")
    r.add_argument("log")
    r.add_argument("--title", default="")
    r.add_argument("--notes", default="")
    r.set_defaults(func=record)

    args = p.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
