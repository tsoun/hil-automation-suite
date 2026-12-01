# HilAutomationSuite

Setpoint response tests of the POI in the SiL of the Hybrid PPC. The tool sends an
active power setpoint to the EMS (IEC 60870-5-104), measures the POI power
(Modbus TCP, meter M2) and, in the same scenario, can send actions to the
simulator over its HTTP API (clouds, faults, trip, breakers...). Every setpoint
change is analysed (t10, t90, settling, overshoot, mean error, sigma, RMS).

```
HilAutomationSuite.csproj      GUI (WPF)
Core/                          everything without UI, shared by the GUI and the runner
Runner/                        HilAutomationSuite.Runner, the headless console runner
Tests/                         xunit tests with fake lab servers on localhost
scenarios/  criteria/          T01 staircase, an events-only example, ST01 stress test
                               (every simulator parameter), T01 criteria
docs/SCENARIOS.md              scenario syntax with simulator events
```

## Build and test

```
dotnet build
dotnet test Tests          # no lab needed: IEC-104, Modbus and the simulator are faked
```

## Files of a run

| File | Content |
| --- | --- |
| `<name>.csv` | as before: `timestamp,time_s,setpoint_kW,output_kW,setpoint_sent_s` |
| `<name>_events.csv`   | one row per simulator action: `event,source,line,action,scheduled_s,sent_s,sent_timestamp,completed_s,http_status,ok,request,result`. `scheduled_s` is the time in the scenario, `sent_s` the time the request really went out (same axis as `time_s`), `sent_timestamp` the wall clock. `source` is `scenario` or `restore`. |
| `<name>_result.json` | (runner only) verdict, steps with their metrics and the events that fell in each, events, criteria checks, restore report |

The GUI loads `<name>_events.csv` together with `<name>.csv` and draws the events as
dashed vertical lines.

## GUI

Choose *Custom list*, write the scenario (`docs/SCENARIOS.md`), set the simulator
address (*Simulator HTTP*). On Start, a scenario with events shows what will be
sent and restored and waits for *Yes*. Stop, closing the window and a crash restore
the simulator.

## Headless runner

```
dotnet run --project Runner -- scenarios/T01_staircase_0-2500-0.txt --criteria criteria/T01.json
dotnet run --project Runner -- scenarios/EV01_meter_504u3_noanswer.txt --dry-run
dotnet run --project Runner -- scenarios/EV01_meter_504u3_noanswer.txt --confirm
dotnet run --project Runner -- --help
```

IEC-104, Modbus and simulator addresses come from the same `settings.json` as the GUI
(`%APPDATA%\HilAutomationSuite\settings.json`, or `--settings <file>`) and can be
overridden with `--iec-ip`, `--iec-port`, `--modbus-ip`, `--modbus-port`, `--sim-ip`,
`--sim-port` and so on.

A scenario with `@` events is **not run without `--confirm`**: the plan is printed and
nothing is sent. `--dry-run` prints the plan (only `GET /status`) and stops.

| Exit code | Meaning |
| --- | --- |
| 0 | pass |
| 1 | the run was fine, a criterion failed |
| 2 | wrong command line, invalid scenario / criteria / settings, or events without `--confirm` (nothing was sent) |
| 3 | the run did not go as scripted: simulator not reachable, an event not accepted, no data, no first setpoint, interrupted, timeout |
| 4 | the simulator could not be restored or the restore could not be checked |

### Criteria file

`criteria/T01.json`: per step, every rule must hold. Metrics: `meanErrorKw`,
`stdDevKw`, `rmsErrorKw` (all over the last 25 % of the step), `overshootKw`,
`overshootPercent`, `t10Seconds`, `t90Seconds`, `settlingSeconds`. `abs` compares the
absolute value; `minSteps` and `skipSteps` select steps. T01 requires |mean error|
< 1 kW, sigma <= 5 kW and overshoot < 50 kW for each of the 11 steps. Sigma is the
sample standard deviation (n-1) of the output, which is not the same as the RMS
error shown in the GUI (the RMS includes the mean error). A step within the
tolerance (50 kW) has no overshoot and passes that rule; a step that never settled
fails it.

The run is finished when the last setpoint has been held and the last event sent,
plus `--tail` seconds (default 5). The last setpoint stays in effect on the EMS.
