<div align="center">

# HIL Automation Suite

**Setpoint-response and robustness testing for a hybrid PV + battery power plant controller
in a software-in-the-loop lab.**

![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![GUI](https://img.shields.io/badge/GUI-WPF-0078D4)
![IEC 60870-5-104](https://img.shields.io/badge/IEC%2060870--5--104-setpoints-2E7D32)
![Modbus TCP](https://img.shields.io/badge/Modbus%20TCP-measurement-E65100)
![Tests](https://img.shields.io/badge/tests-xUnit-6E4C9E)

</div>

![A recorded 19-minute stress run in HIL Automation Suite](docs/images/overview.png)

<sub>A real 19-minute stress run on the lab's hybrid PPC, reopened in the GUI: 15 setpoint
steps, 52 simulator disturbances (dashed lines, drawn at the moment each one was sent), the
±50 kW tolerance band, and the response metrics of every step below. The lab's addresses
are replaced by placeholders in all screenshots.</sub>

---

In the SiL lab, the power plant controller (EMS) runs against a simulated plant: PV
inverters, a battery, meters and a SmartLogger. Testing the controller means sending it an
active-power setpoint, watching the power at the point of interconnection (POI), and doing it
again while the plant misbehaves: clouds, an empty or tripped battery, a meter that stops
answering, a breaker that opens.

HIL Automation Suite scripts this work. A scenario puts setpoints and plant disturbances on
one time axis. Every step is measured and analysed, and the plant is put back the way it was
afterwards. The same scenario runs in the GUI or headless, where exit codes give a pass/fail
verdict.

## Contents

- [Features](#features)
- [A tour of the GUI](#a-tour-of-the-gui)
- [How it fits in the lab](#how-it-fits-in-the-lab)
- [Getting started](#getting-started)
- [Writing a scenario](#writing-a-scenario)
- [Safety in a shared lab](#safety-in-a-shared-lab)
- [Headless runner](#headless-runner)
- [Step-response metrics](#step-response-metrics)
- [Files of a run](#files-of-a-run)
- [Project layout](#project-layout)
- [Testing](#testing)
- [Known limitations](#known-limitations)

## Features

**Drive the plant**

- Active-power setpoints to the EMS over **IEC 60870-5-104** (`C_SE_NC_1`, float in MW). The
  client checks each setpoint for the peer's activation confirmation (`ACT_CON`) or refusal,
  so a setpoint counts as accepted only when the EMS confirms it, not when the socket write
  succeeds.
- POI active power read over **Modbus TCP** (meter M2, I32, holding register 10126).
- Three setpoint modes: random, staircase (optionally back down), or a custom scenario.
- **Simulator disturbances** on the same clock as the setpoints: irradiance, cloud
  variability, PV noise, battery SoC and availability, auxiliary load, grid frequency (with
  ramp) and voltage, forward delay, meter and SmartLogger faults, device communication loss
  and trips, circuit breakers. In the ST01 lab run, all 52 events went out within 15 ms of
  their scheduled time.

**See what happened**

- Live plot of setpoint and measured power, with a tolerance band and a marker for every
  simulator event at its real send time.
- Per-step metrics: t10, t90, settling time, overshoot (kW and %), mean error, σ and RMS
  error. Click a step and the plot zooms to it.
- Reopen earlier runs, overlay them and compare their summaries. Export the steps and runs
  to CSV and the plot to PNG.
- An event log with the protocol details behind a toggle.

**Stay safe in a shared lab**

- Only whitelisted simulator actions can be sent. Raw register writes are not possible.
- Before anything is sent, the tool shows a **plan**: what will be posted, when, and what
  will be restored. The GUI asks for confirmation; the runner requires `--confirm`.
- Whatever the scenario changed is **restored** at the end and checked with `GET /status`.
  This also happens on Stop, on an error, when the window closes and when the process
  exits.

**Automate it**

- A **headless runner** that writes CSV and JSON results and returns CI-style exit codes.
- **Pass/fail criteria** in a JSON file, for example |mean error| < 1 kW, σ ≤ 5 kW and
  overshoot < 50 kW for every step.
- A test suite that needs **no lab**: a fake IEC-104 server, a fake Modbus meter and a fake
  simulator API run on localhost.

## A tour of the GUI

### Each step, measured

![Step 2 selected in the step response table; the plot zooms to it](docs/images/step-zoom.png)

Selecting a row in **Step response** zooms the plot to that step. Here the plant holds
1.5 MW while irradiance drops to 60 % at 40 s and to 20 % at 55 s, then returns to 100 % at
75 s. The controller makes up both drops within a few seconds. The return to full sun causes
the 135 kW overshoot shown in row 2, which dies out in about 8 s. The scenario that caused it
is in the box on the left: setpoint lines (`MW seconds`) and simulator events (`@seconds
action`) in one file.

### Runs, compared

![Two runs of the same scenario overlaid; the Runs tab compares them](docs/images/compare-runs.png)

The same scenario run twice, three hours apart (red 09:12, green 12:13). The two traces
agree everywhere except the cloud section (120–210 s), where the cloud model is random. The
**Runs** tab gives each run's averages and worst cases. The run selected there is the one
analysed in **Step response**.

## How it fits in the lab

```mermaid
flowchart LR
    subgraph suite["HIL Automation Suite"]
        GUI["GUI (WPF)"] --> CORE["Core library"]
        RUN["Runner (console)"] --> CORE
    end
    CORE -- "IEC 60870-5-104<br/>setpoint in MW" --> EMS["Hybrid PPC / EMS"]
    EMS -- "Modbus TCP<br/>control and measurements" --> SIM["Plant simulator<br/>PV · BESS · meters · SmartLogger"]
    CORE -- "HTTP: /set-*, /fault<br/>GET /status" --> SIM
    SIM -- "Modbus TCP<br/>POI active power" --> CORE
```

The tool never talks to the plant devices directly. It commands the EMS as a grid operator
would, measures the result at the POI, and uses the simulator's HTTP API only to change the
plant's environment and to read its state.

| Link | Address (`.env`) | Port and IDs |
| --- | --- | --- |
| IEC-104 to the EMS | `HIL_IEC_IP` | port 2504, common address 1, IOA 50943 |
| Modbus POI meter | `HIL_MODBUS_IP` | port 504, unit 0, register 10126 |
| Simulator HTTP API | `HIL_SIMULATOR_IP` | port 8090 |

The lab's IP addresses are not in the repository. They come from a `.env` file next to
the project; copy [`.env.example`](.env.example) to start one. Environment variables with
the same names take precedence over the file. Without either, the tool uses addresses
from 192.0.2.0/24, a range reserved for documentation that reaches nothing.

These are only defaults. Where an address comes from, highest priority first:

1. The runner's command line: `--iec-ip`, `--modbus-ip`, `--sim-ip`.
2. `settings.json`, which the GUI writes when you press Start or close the window. It's
   in `%APPDATA%\HilAutomationSuite\` and is shared by the GUI and the runner.
3. Environment variables `HIL_IEC_IP`, `HIL_MODBUS_IP`, `HIL_SIMULATOR_IP`.
4. `.env`, read from the working directory or from next to the program.
5. The 192.0.2.x placeholders.

Ports, common address, IOA and register are ordinary settings in the GUI and
`settings.json`.

## Getting started

Requirements: Windows 10 or 11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
Real runs need network access to the lab; the tests don't.

```powershell
git clone https://github.com/tsoun/hil-automation-suite.git
cd hil-automation-suite

Copy-Item .env.example .env   # then put the lab's addresses in .env

dotnet build            # GUI and Core
dotnet test Tests       # runs against fake lab servers, no lab needed
dotnet run              # start the GUI
```

In the GUI, check the addresses on the left, choose a setpoint mode and press **Start**.
For a scenario, choose **Custom list** and paste one of the files from [`scenarios/`](scenarios/).

## Writing a scenario

A scenario is plain text: setpoint steps in order, and simulator events at absolute times.

```text
# MW   seconds                 setpoint steps, in order
1.0    30
1.5    90
2.0    60

@40    irradiance 60           # simulator events, seconds from the start
@55    irradiance 20
@75    irradiance 100
@130   fault device 8 commLost=false trip=true    # trip the BESS
@150   fault clear
```

| Area | Actions |
| --- | --- |
| PV | `irradiance <%>` · `cloud <0-100>` · `noise on\|off` |
| Battery | `soc <index> <%>` · `working <index> on\|off` |
| Grid | `freq <Hz> [ramp <Hz/s>]` · `volt <kV>` |
| Load | `aux <kW> <kvar>` |
| Communication | `fault delay <ms>` · `fault meter <key> <Normal\|NoAnswer\|GatewayError>` · `fault server <smartlogger\|port504> <Normal\|NoResponse\|Offline> [delayMs]` |
| Devices | `fault device <unit> commLost=<bool> trip=<bool>` · `fault cb <1\|2> open\|close` · `fault clear` |

Times can be written as `@20`, `@12.5`, `@1:30` or `@1:02:03`. Values are range-checked and
errors name the line (`Line 7: unknown action "irradience"`). Scenarios written before
events existed still run unchanged. The full reference is in
[docs/SCENARIOS.md](docs/SCENARIOS.md).

Bundled scenarios:

| File | What it does |
| --- | --- |
| [`T01_staircase_0-2500-0.txt`](scenarios/T01_staircase_0-2500-0.txt) | 0 → 2.5 → 0 MW in 500 kW steps of 30 s. Pass/fail criteria in [`criteria/T01.json`](criteria/T01.json). |
| [`EV01_meter_504u3_noanswer.txt`](scenarios/EV01_meter_504u3_noanswer.txt) | Events only: the LV-bus meter stops answering, then recovers. |
| [`ST01_stress_all_parameters.txt`](scenarios/ST01_stress_all_parameters.txt) | 19 minutes, 15 steps, 52 events: one disturbance group per step for every simulator parameter, then all of them at once. |

## Safety in a shared lab

The simulator is shared, and the EMS reacts to every change in real time. So before a
scenario with events starts, the tool reads `GET /status` and prints the plan:

```text
Scenario scenarios/ST01_stress_all_parameters.txt: 15 setpoint steps (19 min 15 s), 52 simulator events.

Simulator: http://<simulator-ip>:8090/

Events to send (52), seconds from the start of the run:
  @      40 s  line 39  POST /set-pv-irradiance {"irradiance":60}
  @      55 s  line 40  POST /set-pv-irradiance {"irradiance":20}
  ...
  @     760 s  line 87  POST /fault {"action":"device","unit":8,"commLost":false,"trip":true}
  ...

At the end, on Stop, on an error and on closing, it will put back:
  - irradiance back to 100 %
  - cloud variability back to 0
  - PV noise back to on
  - SoC 1 back to 92.22 %
  - aux load back to 50 kW, 3 kvar
  - frequency back to 50 Hz (ramp 0.5 Hz/s)
  - voltage back to 20 kV
  - all injected faults: POST /fault {"action":"clear"}
  - working 1: NOT restored

Warnings:
  ! "working 1" is not restored automatically (the meaning of wmIndex is not documented). Add an explicit event to put it back.
```

- **Whitelist.** Every action is a typed record with its own endpoint and validation. There
  is no generic "post this JSON" and no register writes.
- **Confirmation.** The GUI shows this plan in a dialog and starts only on *Yes*. If the
  simulator's state changed while the dialog was open, it shows the plan again. The runner
  prints the plan and sends nothing unless `--confirm` is given.
- **Restore only what was touched.** Values are taken from `GET /status` at the start.
  Frequency goes back with a ramp, and faults are cleared first. Each request is retried,
  then `GET /status` is polled until it matches.
- **Every way out restores.** This covers the end of the scenario, Stop, an exception,
  closing the window, Ctrl+C or SIGTERM in the runner, and process exit. A restore that
  can't be confirmed is reported in a GUI dialog and with runner exit code 4.

## Headless runner

```powershell
# check a scenario and print its plan: GET /status only, nothing sent
dotnet run --project Runner -- scenarios/ST01_stress_all_parameters.txt --dry-run

# run with pass/fail criteria
dotnet run --project Runner -- scenarios/T01_staircase_0-2500-0.txt --criteria criteria/T01.json

# a scenario with simulator events needs --confirm
dotnet run --project Runner -- scenarios/EV01_meter_504u3_noanswer.txt --confirm
```

Console output of a real run against the lab:

```text
Run started. Recording to results\EV01_real_test.csv
  13:57:09.266 INFO    Connecting to Modbus device <modbus-ip>:504...
  13:57:09.327 INFO    Modbus connection established.
  t=   5.1 s | no setpoint yet | output 1439.5 kW | events 0/2
  13:57:19.081 INFO    Simulator @10 s: fault meter 504u3 NoAnswer -> HTTP 200 success (sent at 10.010 s, +10 ms vs schedule)
  t=  10.2 s | no setpoint yet | output 1440.9 kW | events 1/2
  ...
  13:57:34.109 INFO    Simulator @25 s: fault clear -> HTTP 200 success (sent at 25.006 s, +6 ms vs schedule)
  13:57:39.403 INFO    Restoring the simulator (run ended).
  13:57:39.497 INFO    Simulator restored and checked with GET /status.

Run finished after 30.4 s, 107 samples, 0 setpoints, 0 steps.
Simulator restored and checked with GET /status.
No criteria file: the verdict only says whether the run went as scripted.
Result: PASS (exit code 0)
```

When the next event is more than 0.5 s away, the event engine reads `GET /status` after an
event and records what the simulator reported next to the HTTP result. A result JSON excerpt:

```jsonc
{
  "verdict": "PASS",
  "exitCode": 0,
  "events": [
    {
      "number": 1,
      "source": "scenario",
      "action": "fault meter 504u3 NoAnswer",
      "scheduledS": 10,
      "sentS": 10.0105,
      "httpStatus": 200,
      "ok": true,
      "result": "HTTP 200 success; GET /status: faults.active=1, meter 504u3=NoAnswer"
    }
    // ...
  ],
  "simulator": {
    "restoreNeeded": true,
    "restoreOk": true,
    "restoreVerified": true,
    "restoreActions": ["fault clear -> HTTP 200 success"]
  }
}
```

The full file also holds the setpoints, every step with its metrics, the events that fell in
each step, the criteria checks and the IEC-104 confirmation counts.

| Exit code | Meaning |
| --- | --- |
| `0` | Pass |
| `1` | The run went as scripted, but a criterion failed |
| `2` | Invalid command line, scenario, criteria or settings, or events without `--confirm` (nothing was sent) |
| `3` | The run did not go as scripted: simulator unreachable, an event refused, a setpoint rejected by the EMS, no data, interrupted, timeout |
| `4` | The simulator could not be restored, or the restore could not be confirmed |

<details>
<summary>All runner options</summary>

```text
HilAutomationSuite.Runner <scenario.txt> [options]

Options
  --criteria <file>      pass / fail criteria (JSON, see criteria/T01.json)
  --confirm              REQUIRED when the scenario has simulator events (@...):
                         without it the plan is printed and nothing is sent
  --dry-run              check the scenario, print the plan (GET /status only),
                         send nothing and exit 0
  --settings <file>      settings.json (default: %APPDATA%\HilAutomationSuite\settings.json)
  --output <folder>      where the files go (default: ./results)
  --name <name>          file name without extension (default: scenario name + time)
  --tail <seconds>       recording after the scenario has finished (default 5)
  --tolerance <kW>       settling band (default: criteria file, else settings)
  --startup-timeout <s>  give up if the first setpoint / sample does not come (default 30)
  --verbose              also print protocol details

Addresses (default: from the settings)
  --iec-ip <ip>  --iec-port <n>
  --modbus-ip <ip>  --modbus-port <n>  --modbus-unit <n>  --modbus-register <n>
  --sim-ip <ip>  --sim-port <n>  --sim-timeout <seconds>
```

</details>

### Criteria

Criteria are rules that every analysed step must pass. Here is `criteria/T01.json` without
its descriptions:

```jsonc
{
  "name": "T01 staircase 0-2500-0 kW",
  "toleranceKw": 50,
  "minSteps": 11,
  "rules": [
    { "id": "mean_error", "metric": "meanErrorKw", "abs": true, "op": "<",  "limit": 1.0 },
    { "id": "sigma",      "metric": "stdDevKw",                 "op": "<=", "limit": 5.0 },
    { "id": "overshoot",  "metric": "overshootKw",              "op": "<",  "limit": 50.0 }
  ]
}
```

The available metrics are `meanErrorKw`, `stdDevKw` and `rmsErrorKw` (all over the last 25 %
of the step), `overshootKw`, `overshootPercent`, `t10Seconds`, `t90Seconds` and
`settlingSeconds`. `abs` compares the absolute value. `minSteps` and `skipSteps` control
which steps are checked. A step smaller than the tolerance has no overshoot and passes that
rule; a step that never settled fails it.

## Step-response metrics

Each setpoint change is one step.

| Metric | Definition |
| --- | --- |
| From | Mean output over the 1 s before the step; Δ = To − From |
| t10 / t90 | Time from sending the setpoint until the output has covered 10 % / 90 % of Δ |
| Settling | Time after which the output stays within ± tolerance of the setpoint until the next step |
| Overshoot | Largest excursion past the setpoint, in kW and % of \|Δ\|. Counted only for steps that settled, so a shortfall caused by low available power is not counted as overshoot |
| Mean / RMS error | Output − setpoint over the last 25 % of the step |
| σ | Sample standard deviation of the output over the last 25 % of the step (the RMS error also includes the mean error) |

`>` in the table means the threshold was not reached before the next step. Steps with
\|Δ\| ≤ tolerance get no t10, t90 or overshoot.

## Files of a run

| File | Content |
| --- | --- |
| `<name>.csv` | `timestamp,time_s,setpoint_kW,output_kW,setpoint_sent_s` |
| `<name>_events.csv` | One row per simulator action: `event,source,line,action,scheduled_s,sent_s,sent_timestamp,completed_s,http_status,ok,request,result`. `scheduled_s` is the time in the scenario, `sent_s` the time the request really went out (same axis as `time_s`), `sent_timestamp` the wall clock. `source` is `scenario` or `restore`. |
| `<name>_result.json` | Runner only: verdict, steps with their metrics and events, criteria checks, IEC-104 confirmations, restore report |

By default the GUI records every run to CSV while it runs, so a crash loses nothing. **Open
CSV...** loads `<name>.csv` together with its `<name>_events.csv`.

## Project layout

```text
HilAutomationSuite.csproj   GUI (WPF): view, view model, plot
Core/                       everything without UI, shared by the GUI and the runner
  LabEnvironment.cs           lab addresses from the environment or .env
  Iec104Client.cs             IEC-104 client: setpoints, ACT_CON check
  ModbusReader.cs             POI power over Modbus TCP
  StepAnalysis.cs             step detection and metrics
  Scenario/                   scenario parser
  Simulator/                  HTTP client, action whitelist, event engine, plan and restore
  Criteria/                   pass/fail rules
Runner/                     HilAutomationSuite.Runner, the headless console runner
Tests/                      xUnit tests with fake IEC-104, Modbus and simulator servers
scenarios/  criteria/       example scenarios and the T01 criteria
docs/                       scenario reference, screenshots
.env.example                template for the lab's addresses (.env itself is not committed)
```

## Testing

```powershell
dotnet test Tests
```

The 87 tests run without the lab. The fakes stand in for each part of it: a first-order
plant behind a fake Modbus meter, a fake IEC-104 server that drops the connection after
`STARTDT` (as the lab's does) and can confirm, refuse or ignore setpoints, and a fake
simulator API that can fail requests, answer slowly or answer without success. The tests
cover the scenario parser,
the simulator client and event engine, plan and restore, criteria, IEC-104 confirmations,
and the runner end to end, exit codes included.

## Known limitations

- The GUI is Windows-only (WPF). Core and the runner target plain `net8.0` but have only been
  run on Windows.
- The lab's IEC-104 server closes the connection about 0.5 s after `STARTDT`, so the client
  reconnects for every setpoint. The CSV records when each setpoint actually went out.
- Setpoint hold times count from the actual send, so steps drift slightly against the sum of
  the hold times. Events use the absolute run clock.
- `fault clear` clears every fault in the simulator, including faults injected by other users.
  The plan warns when the simulator already has active faults.
- `working` cannot be restored automatically, because the API doesn't document what
  `wmIndex` refers to. A scenario that changes it must change it back itself.
