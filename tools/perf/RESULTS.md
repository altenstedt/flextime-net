# flextimed benchmark results

One section per recorded run of `tools/perf/run.sh`, newest first; the
raw JSON is in `results/`. Compare two with
`python3 -I tools/perf/perf.py compare <a.json> <b.json>`. See README.md
for what each measure is and how noisy it is.

<!-- results: newest first -->

## 2026-12-04 7.27.7 a5dbf09

- Result: `results/2026-12-04-7.27.7-a5dbf09.json`
- Binary: 16,756,144 bytes; API: flextime-api 30aeada (TestApi)
- Machine: Mac16,8, Apple M4 Pro, 14 cores, 48 GB, macOS 27.2.1 (26B131), battery; load at start { 1.29 2.62 3.21 }
- History: 690 days, 4694 files, 220,705 measurements
- Notes: Place probe without scutil or arp (SystemConfiguration and a sysctl route dump), place reads held while the screen is locked, network-change events only with location on, skipped syncs silent and sync.log rotated at 1 MB. The benchmark counts listen's own process only, so the scutil it no longer starts (about 260 M instructions per probe as a process of its own) does not show here; listen's in-process probe costs a few ms per read instead. Baseline for this branch: results/2026-12-04-7.27.7-1c86d43.json (7.27.7, same day): skipped sync 249 M instructions. Mac in use, on battery.

Medians (p90 in brackets) of 15 runs for startup and sync, 3 for listen (180 s windows).

| Measure | Median | p90 |
| --- | ---: | ---: |
| `--version` wall ms | 22.2 | 28.3 |
| `--version` peak footprint MB | 12.9 | 12.9 |
| `--help` wall ms | 19.1 | 19.9 |
| `--help` peak footprint MB | 11.0 | 11.0 |
| sync no-op CPU ms | 32.0 | 34.9 |
| sync no-op wall ms | 41 | 45 |
| sync no-op peak footprint MB | 9.9 | 9.9 |
| sync no-op instructions (M) | 248 | 249 |
| sync no-op requests | 0 | 0 |
| sync new minute CPU ms | 51.4 | 54.1 |
| sync new minute wall ms | 68 | 71 |
| sync new minute peak footprint MB | 19.2 | 19.3 |
| sync new minute instructions (M) | 437 | 438 |
| sync new minute requests | 2 | 2 |
| listen idle CPU-s/hour | 0.25 | 0.27 |
| listen idle package-idle wakeups/min | 0.0 | 0.3 |
| listen idle interrupt wakeups/min | 7.0 | 7.0 |
| listen idle instructions (M)/min | 7.1 | 7.2 |
| listen footprint MB | 17.4 | 17.4 |
| listen threads | 9 | 11 |
| listen open fds | 7 | 7 |
| listen pipes | 2 | 2 |
| listen `/` open (not cwd) | 0 | 0 |
| listen under file churn CPU-s/hour | 0.75 | 0.79 |
| listen under churn interrupt wakeups/min | 6.3 | 6.3 |
| listen CPU-s/hour added by file churn | 0.52 | |

Requests per sync new minute run:

- GET /{id}/summary?api-version=1.5&since=…: 1
- PATCH /{id}: 1


## 2026-12-04 7.27.6 43b7f7e

- Result: `results/2026-12-04-7.27.6-43b7f7e.json`
- Binary: 16,772,816 bytes; API: flextime-api ef739bb (TestApi)
- Machine: Mac16,8, Apple M4 Pro, 14 cores, 48 GB, macOS 27.2.1 (26B131), mains; load at start { 4.00 5.54 6.10 }
- History: 690 days, 4694 files, 220,705 measurements
- Notes: Seven fixes plus four commits: dates read without the culture parser (token expiry, reconcile stamp, cache-file dates, file names), measurement files filtered as listed, the window listed once per pass, and the scheduled sync's skip decided before the host is built. Instructions include about 70 M of sandbox-exec's own start (a bare /usr/bin/true under it is 80 M against 10 M without). Mac in use, mains power.

Medians (p90 in brackets) of 15 runs for startup and sync, 3 for listen (180 s windows).

| Measure | Median | p90 |
| --- | ---: | ---: |
| `--version` wall ms | 22.8 | 27.6 |
| `--version` peak footprint MB | 12.9 | 12.9 |
| `--help` wall ms | 19.6 | 20.2 |
| `--help` peak footprint MB | 11.0 | 11.0 |
| sync no-op CPU ms | 33.3 | 34.7 |
| sync no-op wall ms | 43 | 45 |
| sync no-op peak footprint MB | 10.0 | 10.1 |
| sync no-op instructions (M) | 250 | 251 |
| sync no-op requests | 0 | 0 |
| sync new minute CPU ms | 52.5 | 54.2 |
| sync new minute wall ms | 69 | 74 |
| sync new minute peak footprint MB | 19.2 | 19.3 |
| sync new minute instructions (M) | 437 | 438 |
| sync new minute requests | 2 | 2 |
| listen idle CPU-s/hour | 0.12 | 0.17 |
| listen idle package-idle wakeups/min | 0.0 | 0.0 |
| listen idle interrupt wakeups/min | 6.7 | 7.2 |
| listen idle instructions (M)/min | 3.1 | 4.0 |
| listen footprint MB | 16.2 | 16.2 |
| listen threads | 8 | 10 |
| listen open fds | 7 | 7 |
| listen pipes | 2 | 2 |
| listen `/` open (not cwd) | 0 | 0 |
| listen under file churn CPU-s/hour | 0.64 | 0.64 |
| listen under churn interrupt wakeups/min | 7.3 | 7.3 |
| listen CPU-s/hour added by file churn | 0.49 | |

Requests per sync new minute run:

- GET /{id}/summary?api-version=1.5&since=…: 1
- PATCH /{id}: 1


## 2026-12-04 7.27.6 c2a6181 — the seven fixes, before the startup work

- Result: `results/2026-12-04-7.27.6-c2a6181.json`
- The seven fixes after the baseline (config watcher off, no HTTP clients
  for listen, tool pipes closed, sync agent as a background process,
  hostname once a day, skip an unchanged scheduled sync, no concurrent
  GC), before the commits measured in 43b7f7e above. The skip removed
  both requests from a no-op sync but little of its CPU (454 M
  instructions), and a sync with a new minute rose to 678 M from 602 M.
  Compare with `perf.py compare`.

## 2026-12-04 7.27.6 5c945c0 — baseline (7.27.6 + loopback API URI)

- Result: `results/2026-12-04-7.27.6-5c945c0.json`
- Binary: 16,756,160 bytes; API: flextime-api 40f7aa4 (TestApi)
- Machine: Mac16,8, Apple M4 Pro, 14 cores, 48 GB, macOS 27.2.1 (26B131), battery; load at start { 2.41 2.56 2.51 }
- History: 690 days, 4694 files, 220,705 measurements
- Notes: Mac in use (agent builds running), mains power. Sync medians across three benchmark runs: no-op CPU 76.0 / 83.2 / 80.4 ms, instructions 600 / 596 / 596 M; new-minute CPU 75.9 / 77.9 / 77.2 ms. Listen idle windows: 1.21 / 0.50 / 0.83 CPU-s/h, interrupt wakeups 13.3 / 13.7 / 14.0 per min; churn windows 7.23 / 7.25 / 7.48 CPU-s/h. First full sync (fresh API): 865 ms CPU, 4.1 s wall, 51 MB, 550 requests (509 PATCH day, 39 PATCH places). Variant DOTNET_hostBuilder__reloadConfigOnChange=false (one 70 s run, same day): idle 0.21 CPU-s/h, churn 0.21 (no change), `/` no longer open, wakeups unchanged; the config watcher on / is what file activity costs.

Medians (p90 in brackets) of 15 runs for startup and sync, 3 for listen (180 s windows).

| Measure | Median | p90 |
| --- | ---: | ---: |
| `--version` wall ms | 27.4 | 30.9 |
| `--version` peak footprint MB | 13.8 | 13.8 |
| `--help` wall ms | 24.2 | 24.7 |
| `--help` peak footprint MB | 12.0 | 12.1 |
| sync no-op CPU ms | 76.0 | 88.4 |
| sync no-op wall ms | 90 | 103 |
| sync no-op peak footprint MB | 21.0 | 21.0 |
| sync no-op instructions (M) | 600 | 603 |
| sync no-op requests | 2 | 2 |
| sync new minute CPU ms | 75.9 | 80.1 |
| sync new minute wall ms | 94 | 98 |
| sync new minute peak footprint MB | 21.0 | 21.0 |
| sync new minute instructions (M) | 602 | 604 |
| sync new minute requests | 3 | 3 |
| listen idle CPU-s/hour | 0.83 | 1.14 |
| listen idle package-idle wakeups/min | 0.0 | 0.3 |
| listen idle interrupt wakeups/min | 13.7 | 13.9 |
| listen idle instructions (M)/min | 16.4 | 59.4 |
| listen footprint MB | 20.2 | 20.4 |
| listen threads | 12 | 13 |
| listen open fds | 13 | 13 |
| listen pipes | 4 | 4 |
| listen `/` open (not cwd) | 2 | 2 |
| listen under file churn CPU-s/hour | 7.25 | 7.44 |
| listen under churn interrupt wakeups/min | 22.0 | 22.8 |
| listen CPU-s/hour added by file churn | 6.66 | |

Requests per sync noop run:

- GET /{id}/summary?api-version=1.5&since=…: 1
- PUT /{id}/hostname?api-version=1.7: 1

Requests per sync new minute run:

- GET /{id}/summary?api-version=1.5&since=…: 1
- PATCH /{id}: 1
- PUT /{id}/hostname?api-version=1.7: 1

