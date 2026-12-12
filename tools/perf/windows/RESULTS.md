# flextimed benchmark results on Windows

One section per recorded run of `tools/perf/windows/run.ps1`, newest
first; the raw JSON is in `../results/` with a `-windows` suffix. Rows
are named as in `tools/perf/RESULTS.md` where the measure is the same;
see README.md for how each is taken and how noisy it is.

<!-- results: newest first -->

## 2026-12-12 7.28.15 9f442b8

- Result: `results/2026-12-12-7.28.15-9f442b8-windows.json`
- Binary: flextimed 18,341,888 bytes, flextimedw 1,592,832 bytes; API: flextime-api ca9bd6a (TestApi)
- Machine: Intel Core i9-13900HX (base 2.42 GHz), 32 logical cores, Windows 11 Home 10.0.26300, mains; Defender real-time on
- History: 690 days, 4675 files, 220,511 measurements
- Notes: First Windows run. Laptop mostly unattended during the run, so the listen windows are the away case (no input, no minute written). Location off for the benchmark user, so no place probe or arp.exe. CPU from cycles at the base clock; process times are in 15.6 ms ticks. "Task" rows are sync as the scheduled task runs it (flextimedw --log, flextimed, conhost); "before 7.28.14" is the task without --log, as every Windows sync ran until then.

Medians (p90 in brackets) of 15 runs for startup and sync, 3 for listen (180 s windows).

| Measure | Median | p90 |
| --- | ---: | ---: |
| `--version` wall ms | 37.9 | 63.4 |
| `--version` peak private MB | 10.8 | 10.8 |
| `--version` cycles (M) | 78 | 119 |
| `--help` wall ms | 39.6 | 52.3 |
| `--help` peak private MB | 9.3 | 9.3 |
| sync no-op CPU ms | 27.7 | 53.7 |
| sync no-op wall ms | 35 | 69 |
| sync no-op peak private MB | 6.6 | 6.7 |
| sync no-op peak working set MB | 17.1 | 17.1 |
| sync no-op cycles (M) | 67 | 130 |
| sync no-op requests | 0 | 0 |
| sync new minute CPU ms | 61.2 | 68.5 |
| sync new minute wall ms | 78 | 96 |
| sync new minute peak private MB | 16.2 | 16.3 |
| sync new minute cycles (M) | 148 | 166 |
| sync new minute requests | 2 | 2 |
| task sync no-op CPU ms, all processes | 58.0 | 78.8 |
| task sync no-op wall ms | 69 | 88 |
| task sync no-op processes per run | 3 | 3 |
| task sync no-op peak private MB (largest process) | 6.6 | 6.6 |
| task sync no-op requests | 0 | 0 |
| task sync no-op Defender CPU ms | 144.6 | 161.3 |
| task sync new minute CPU ms, all processes | 90.4 | 109.9 |
| task sync new minute wall ms | 110 | 129 |
| task sync new minute processes per run | 3 | 3 |
| task sync new minute Defender CPU ms | 251.4 | 275.7 |
| before 7.28.14: task sync no-op CPU ms, all processes | 84.6 | 107.4 |
| before 7.28.14: task sync no-op wall ms | 99 | 124 |
| before 7.28.14: task sync no-op requests | 1 | 1 |
| listen idle CPU-s/hour | 0.08 | 0.12 |
| listen idle context switches/min | 3.0 | 3.0 |
| listen idle cycles (M)/min | 3.1 | 4.7 |
| listen private MB | 12.1 | 12.1 |
| listen working set MB | 26.2 | 26.2 |
| listen threads | 7 | 7 |
| listen handles | 225 | 227 |
| listen idle write operations/min | 0.0 | 0.3 |
| listen under file churn CPU-s/hour | 0.07 | 0.08 |
| listen under churn context switches/min | 2.7 | 2.7 |
| Defender CPU-s/hour while listen idles | 54.09 | 88.82 |
| listen CPU-s/hour added by file churn | -0.01 | |
| Defender CPU-s/hour with no flextimed (baseline) | 34.56 | |

Requests per sync new minute run:

- GET /{id}/summary?api-version=1.4&since=…: 1
- PATCH /{id}: 1

Requests per sync noop task unlogged run:

- GET /{id}/summary?api-version=1.4&since=…: 1


Defender, net of starting a process as the benchmark user (control: `cmd /c exit` started the same way, median 163 ms of MsMpEng CPU per start, mostly the logon):

- sync no-op, direct or through the task: not distinguishable from the control (105 and 145 ms).
- sync new minute: about 30 ms direct, about 90 ms through the task (193 and 251 ms).
- before 7.28.14, task no-op: about 40 ms (205 ms), and 6 write operations a run against 1 now.
- One rewrite of a measurement file as listen flushes a minute: 5.2 ms (60 rewrites against 60 waits, three times each: 925, 866, 843 against 555, 709, 251 ms).

arp.exe, measured apart (location on, the installed listen):

- One run of `arp.exe -a <router>` as listen starts it: 26 ms CPU, 34 ms wall, about 32 ms of Defender CPU (medians of 15).
- The installed listen started it once in 25 minutes (12:38, a quiet network); GatewayMac can start it twice when the router is not cached.

Live, the installed 7.28.15 listen (location on, in use part of the time): 0.58 CPU-s in its first 68 minutes, startup included (about 0.5 CPU-s/hour after the first 23 minutes), 15.3 MB private, 7 threads, 260 handles; its launcher 2.7 MB private and no measurable CPU; sync.log 1.5 KB in 75 minutes.
