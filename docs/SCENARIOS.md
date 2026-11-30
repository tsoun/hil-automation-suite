# Scenario syntax (Custom list and the runner)

One item per line. Fields are separated by spaces, a tab or `;`. `.` or `,` is
the decimal separator. Everything after `#` is a comment. Keywords are not case
sensitive. Scenarios written before simulator events existed work unchanged.

```
# MW   seconds
1.5    60                       # setpoint step: 1.5 MW, held for 60 s
@20  irradiance 40              # simulator event at t = 20 s
@40  fault meter 504u3 NoAnswer
@50  fault clear
@55  soc 1 80
```

## Time of an event

`@<time>` is in **seconds from the start of the run**, on the same clock as
`time_s` in the CSV. It is not tied to the setpoint steps: each setpoint is
held from the moment it was really sent (reconnect included), so the steps drift
a little against the sum of the hold times. The events file tells where each event
fell in relation to the setpoints.

Forms: `@20`, `@12.5`, `@20s`, `@1:30` (minutes:seconds), `@1:02:03`
(hours:minutes:seconds). Events may be in any order; they are sent in time order
(same time: file order). A scenario may have only events. Then no setpoint is
sent and IEC-104 is not used.

Events are sent once, so "Repeat when finished" can not be combined with them.

## Actions

Only these exist (a whitelist; there is no `/write-register`). The body shown is what
is posted.

| Line | Endpoint and body |
| --- | --- |
| `freq <Hz> [ramp <Hz/s>]` | `/set-freq` `{"frequency":49.5,"rampHzPerSec":0.5}` (ramp only if given; no ramp = step) |
| `volt <kV>` | `/set-volt` `{"voltage":20.5}` |
| `soc <index> <%>` | `/set-soc` `{"socIndex":1,"socValue":80}` |
| `working <index> on\|off` | `/set-working` `{"wmIndex":1,"wmState":true}` |
| `irradiance <%>` | `/set-pv-irradiance` `{"irradiance":75}` |
| `cloud <0-100>` | `/set-cloud-variability` `{"variability":30}` |
| `noise on\|off` | `/set-pv-noise` `{"enabled":true}` |
| `aux <kW> <kvar>` | `/set-aux-load` `{"kw":50,"kvar":-10}` |
| `fault server <smartlogger\|port504> <Normal\|NoResponse\|Offline> [delayMs]` | `/fault` `{"action":"server","server":"smartlogger","mode":"NoResponse","delayMs":500}` (delayMs is always sent, 0 if left out) |
| `fault meter <504u0..504u3> <Normal\|NoAnswer\|GatewayError>` | `/fault` `{"action":"meter","meter":"504u3","mode":"NoAnswer"}` |
| `fault delay <ms>` | `/fault` `{"action":"forwardDelay","delayMs":2000}` |
| `fault device <unit 1-8> commLost=<bool> trip=<bool>` | `/fault` `{"action":"device","unit":1,"commLost":true,"trip":true}` (both are required) |
| `fault cb <1\|2> open\|close` | `/fault` `{"action":"cb","cb":1,"open":true}` |
| `fault clear` | `/fault` `{"action":"clear"}` |

Booleans: `on`/`off`, `true`/`false`, `yes`/`no`, `1`/`0`.

Meter keys: `504u0` POI, `504u1` M1, `504u2` M3, `504u3` LV bus.

Range checks catch typos before anything is sent (frequency 40-60 Hz, voltage 1-40 kV,
SoC / irradiance / cloud 0-100, aux 0..1000 kW and -1000..1000 kvar, delays up to
60000 ms). They are sanity limits of this tool, not the simulator's.

Errors name the line: `Line 7: unknown action "irradience". Actions: freq, volt, ...`.

## What is restored

Before a run with events, the tool reads `GET /status`, shows what will be sent
and what will be put back, and asks for confirmation (GUI) or needs `--confirm`
(runner). At the end, on Stop, on an error, when the window closes and when the
process ends, it restores **only what the scenario touched**:

| Touched | Restored |
| --- | --- |
| any `fault ...` | `{"action":"clear"}` (this also clears faults somebody else injected; the plan warns when the simulator already has faults) |
| `freq` | frequency read at the start (`kpi.frequencyHz`), with a ramp of 0.5 Hz/s |
| `volt` | `kpi.voltageKv` |
| `soc <i>` | `bess[i].soc` |
| `irradiance`, `cloud`, `noise` | `irradiance`, `cloudVariability`, `pvNoise` |
| `aux` | `kpi.auxKw`, `kpi.auxKvar` |
| `working` | **not restored**: the API does not say what `wmIndex` counts. The plan lists it as a warning; add an explicit event to put it back. |

Afterwards `GET /status` is read again and compared with what was restored. A
restore that fails is retried and, if it still fails, reported (GUI dialog, runner
exit code 4).

The EMS setpoint is not part of this: the last setpoint stays in effect.
