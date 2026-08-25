# doover-dotnet

A client library for writing **Doover device applications and cloud processors in
C#** — the .NET counterpart to [`pydoover`](https://github.com/getdoover/pydoover), alongside
[`doover-rs`](https://github.com/getdoover/doover-rs) for Rust.

Device apps talk to the local **Doover Device Agent** (DDA) over gRPC to read and
write channels (aggregates, messages, events); this repository wraps that
contract in an idiomatic async API plus a `DooverHost` runtime that mirrors
pydoover's `run_app` lifecycle. Cloud processors talk HTTP to `data.doover.com`
instead, one event per Lambda invocation.

Status: the DDA client, the declarative config/tags/UI framework with byte-exact
`doover_config.json` export, the app runtime (`ui_state` publishing, `ui_cmds`
command dispatch, RPC, notifications), the hardware sidecar clients, the cloud
data client and the processor runtime are ported and tested against
pydoover-generated fixtures. See [the roadmap](#roadmap) for what is left.

## Layout

- **`protos/`** — the `.proto` files, vendored from pydoover (`protos/*.proto`).
  One line is added per file, `option csharp_namespace`, because protoc has no
  command-line equivalent; `scripts/vendor-protos.py` re-vendors reproducibly so
  the diff shows any real drift.
- **`src/Doover.Protocol/`** — `Grpc.Tools` codegen for the device agent,
  platform interface, modbus interface and `grpc.health.v1`. Client *and* server
  stubs, so the tests can stand up in-process fakes of the sidecars.
- **`src/Doover/`** — the library.
  - `Docker/DeviceAgentClient.cs` — aggregates, messages, one-shots, event
    subscriptions. Speaks the lossless **`data_json`** encoding (it requests
    `WIRE_FORMAT_JSON_ONLY`, so the agent never builds the lossy protobuf
    `Struct`), maps `ResponseHeader` to typed exceptions (404 →
    `NotFoundException`), and ports pydoover's `validate_payload`.
  - `Docker/DooverApplication.cs` + `Docker/DooverHost.cs` — the application base
    class (typed `Config`/`Tags`/`Ui`, `SetupAsync`/`MainLoopAsync`/the event
    callbacks) and the drift-corrected run loop with the built-in `export`
    subcommand.
  - `Config/`, `Tags/`, `Ui/` — the declarative framework (attribute-driven
    schema emission, typed `Tag<T>` handles, UI element classes and the
    `ui_state`/`ui_cmds` runtime).
  - `ChannelBackend.cs` + `Rpc/RpcManager.cs` — the transport-agnostic channel
    interface and the `dv-rpc` RPC manager built on it.
  - `Api/DataClient.cs` — the async HTTP client for data.doover.com, also an
    `IChannelBackend`.
  - `Processor/` — the cloud processor runtime (`DooverProcessor`, the dispatch
    pipeline, the `TagsManagerProcessor` port, invocation summaries).
  - `Testing/MockChannelBackend.cs` — an in-memory recording backend for unit
    tests.
  - `Docker/PlatformClient.cs` / `Docker/ModbusClient.cs` — the hardware sidecar
    clients.
- **`src/Doover.Lambda/`** — the AWS Lambda bootstrap for processors. Its own
  package so a processor's logic, and the pipeline it runs on, stay testable
  without an AWS dependency.
- **`src/Doover.Cli/`** — the `doover` CLI over the three sidecars.
- **`examples/LevelSensor/`** — a faithful port of the Python
  `analog-level-sensor` (typed config including the volume curve, live tags,
  runtime UI promotion), exporting its own byte-identical `doover_config.json`.

## Quick start

Declare typed tags and UI (and optionally a config class), and the runtime loads
the deployment config, attaches the tags, builds and publishes the UI, and
dispatches user commands back to the app:

```csharp
using Doover.Config;
using Doover.Docker;
using Doover.Tags;
using Doover.Ui;

public sealed class MyConfig
{
    [Config(Description = "Analog input pin number")]
    public long AiPin { get; set; }

    [Config(Description = "How often to poll (Hz)", Default = 1.0)]
    public double PollingFrequency { get; set; }
}

public sealed class MyTags : TagsCollection
{
    [Tag(Live = true, DefaultNull = true)]
    public Tag<double> Level { get; private set; } = null!;
}

public sealed class MyUi : UiTree
{
    public MyUi(MyTags tags)
    {
        Level = new NumericVariable("Level").WithUnits("%").WithValue(tags.Level);
        Pump = new Switch("Pump");
    }

    public NumericVariable Level { get; }
    public Switch Pump { get; }
}

public sealed class MyApp : DooverApplication<MyConfig, MyTags, MyUi>
{
    private double _reading;

    protected override MyUi BuildUi(MyTags tags) => new(tags);

    public override TimeSpan LoopTargetPeriod =>
        TimeSpan.FromSeconds(1.0 / Config.PollingFrequency);

    protected override async Task MainLoopAsync(DooverContext ctx, CancellationToken ct)
    {
        _reading += 1.0;
        await Tags.Level.SetAsync(_reading, ct);
    }

    protected override Task OnUiCommandAsync(
        DooverContext ctx, UiCommand command, CancellationToken ct)
    {
        if (command.Is(Ui.Pump))
        {
            Console.WriteLine($"pump set to {command.AsBool()}");
        }

        return Task.CompletedTask;
    }
}

// Program.cs
return await DooverHost.RunAsync<MyApp>(args);
```

Every app binary gets a built-in `export` subcommand that writes the config and
UI JSON schemas without connecting to an agent — byte-identical to pydoover's
export, and merge-preserving every other key in the file:

```sh
my-app export [doover_config.json] [--app-name NAME]
```

Env vars and arguments match pydoover: `DDA_URI` (default
`localhost:50051`), `APP_KEY`, `CONFIG_FP`, `PLT_URI`, `MODBUS_URI`,
`HEALTHCHECK_PORT`, `REMOTE_DEV`, `DEBUG`.

### Reading tags

pydoover's `tag.get()` and doover-rs' `Option<T>` both distinguish "never set"
from "set to zero". C# has no `Option`, so a tag exposes that distinction
explicitly rather than papering over it with `default(T)`:

```csharp
if (tags.Level.TryGet(out var level)) { /* … */ }
var level = tags.Level.GetOr(0.0);
var raw = tags.Level.GetJson();   // the underlying JSON, or null
```

## Processors (AWS Lambda)

The same library builds **event-driven cloud apps**: one Lambda invocation
handles one event (message create, aggregate update, deployment, schedule,
ingestion endpoint, manual invoke) over HTTP against `data.doover.com` — the port
of `pydoover.processor`. The runner upgrades the event's minimal JWT via the
subscription/schedule info endpoint (full token plus `agent_id`/`app_key` and
seeded `tag_values`/`ui_cmds`/`deployment_config`), applies pydoover's filters
and the `tag_values` self-loop guard, commits buffered tags once, and fans an
invocation summary out to the `dv_proc_config.inv_targets` channels.

```csharp
using Doover.Models;
using Doover.Processor;
using Doover.Utils;

public sealed class MyProcessor : DooverProcessor
{
    protected override async Task OnMessageCreateAsync(
        ProcessorContext ctx, MessageCreateEvent e, CancellationToken ct)
    {
        var count = JsonUtil.AsLong(ctx.GetTag("count")) ?? 0;
        ctx.SetTag("count", count + 1);      // committed once, at the end
        await ctx.SendNotificationAsync(new Notification("processed a message"), ct);
    }
}

// Program.cs
await Doover.Lambda.LambdaProcessorHost.RunAsync<MyProcessor>();
```

Events you don't override are recorded as skipped (`no_handler`) in the
invocation summary — and, because C# can see which methods a subclass actually
overrode, that skip happens *before* the token upgrade, exactly where pydoover
puts it.

For local development and tests,
`ProcessorHost.HandleEventAsync<MyProcessor>(eventJson)` runs one invocation
without Lambda (SNS-wrapped or raw events) and returns the summary body;
`MockChannelBackend` covers unit tests of anything written against
`IChannelBackend`.

Publish for the `provided.al2023` runtime:

```sh
dotnet publish -c Release -r linux-arm64 --self-contained false -p:PublishReadyToRun=true
```

## The CLI

```sh
doover device_agent <cmd> [args...]
doover platform     <cmd> [args...]
doover modbus       <cmd> [args...]
```

Subcommand and argument names match pydoover's (snake_case, with kebab-case
accepted everywhere), so existing device scripts keep working. Results print as
JSON on stdout; errors go to stderr with a nonzero exit.

Install it as a global tool — the command is `doover` even though the assembly is
`doover-cli`:

```sh
dotnet tool install --global Doover.Cli
```

Note the command name is deliberately the same as pydoover's and doover-rs' — they
are replacements for each other, so you install one. On a machine that has more
than one, `~/.local/bin` (pip) usually shadows `~/.dotnet/tools` (dotnet tool);
check with `type -a doover` if a flag you expect isn't recognised.

pydoover's `--shell` is deliberately rejected. It existed only to amortise
Python's ~0.8 s interpreter startup across calls, which this binary doesn't pay;
callers that probe for it (doover-cockpit's shell transport) treat the rejection
as "unsupported" and fall back to one-off spawns, which here is the faster path.

## Build & test

```sh
dotnet build
dotnet test
# export the example app's schemas
dotnet run --project examples/LevelSensor -- export /tmp/doover_config.json \
  --app-name analog_level_sensor
# run the example against a local agent (SIMULATE_AI=1 synthesises a 4-20 mA signal)
DDA_URI=127.0.0.1:50051 APP_KEY=analog_level_sensor_1 SIMULATE_AI=1 \
  dotnet run --project examples/LevelSensor -c Release
```

### How parity is verified

The tests are not hand-written expectations of what pydoover probably does. They
replay **fixtures generated by running pydoover itself**, shared verbatim with
doover-rs (`tests/Doover.Tests/Fixtures/Compat/`):

| Fixture | Covers |
|---|---|
| `diffs.json` | 500+ `apply_diff`/`generate_diff` cases, including Python's `1 == 1.0` numeric equality |
| `config_schemas.json` | conditional `show_if` schema emission, key order included |
| `ui_elements.json` | 42 UI elements' `to_dict()` output, key order included |
| `log_triggers.json` | every `log_on=` trigger's fire/no-fire decisions |
| `payload_validation.json` | `validate_payload`'s accept/reject boundary |
| `snowflakes.json` | the snowflake bit layout |
| `io_details.json` | the `getIoDetails` fallback from an IO table |
| `float_reprs.json` | 550 CPython `repr(float)` cases, carried as IEEE-754 bits |

The first seven are shared verbatim with doover-rs; `float_reprs.json` is
generated by `scripts/gen-float-repr-fixture.py` and is specific to this port —
.NET and CPython disagree on when a float switches to scientific notation, so the
rule is ported rather than delegated, and this is what proves it.

On top of that, `ExportGoldenTests` re-exports the real
`analog-level-sensor`'s checked-in `doover_config.json` and asserts the file is
**byte-identical** — which pins the config schema, the UI schema, the
`json.dumps(indent=4)` formatting and the absence of a trailing newline in one
assertion.

The gRPC layer is covered by in-process fakes of all three sidecars
(`FakeDeviceAgent`, `FakePlatformInterface`, `FakeModbusInterface`) served over
the real transport by Kestrel, so the `data_json` codec, the
header-to-exception mapping, proto field presence (a default write must *omit*
`qos` and `agent_id`, not send their defaults), the subscription stream, the
shared channel's retry-on-`Unavailable` and deadline handling, the tags
runtime's buffering and the whole application lifecycle are exercised end to end
rather than mocked. The cloud data client runs against a scripted
`HttpMessageHandler` that records what went out, and the processor pipeline runs
whole invocations — token upgrade, filters, handler, tag commit, invocation
summary — against the same recorder.

The CLI is covered the same way: `Program.RunAsync` is driven with real argument
vectors against a fake agent, over injected writers, so what a device script
types is checked against what lands on the wire and what prints on stdout.

`dotnet test` runs 436 tests.

## Releasing

Packages go to [nuget.org](https://www.nuget.org) — the C# equivalent of PyPI.
Releases are cut from a git tag, so the version lives in one place instead of
being edited into `Directory.Build.props` and drifting from what shipped.

```sh
git tag v0.1.0
git push origin v0.1.0
```

That runs `.github/workflows/release.yml`, which derives the version from the tag,
builds, runs the tests, packs all four packages plus symbol packages, pushes them
to nuget.org in dependency order, and opens a GitHub release with the packages
attached. It needs a `NUGET_API_KEY` repository secret; without one the pack still
runs and uploads the packages as build artifacts, so tagging is a safe dry run.

To pack locally without publishing:

```sh
dotnet pack -c Release -p:Version=0.1.0 -o ./artifacts
```

Packages carry a symbol package and SourceLink, so a consumer can step into this
library's source straight from NuGet.

## Why C#

The same argument as doover-rs, one tier down: a compiled runtime with a real
async scheduler and one persistent HTTP/2 connection replaces a Python client
that historically opened a channel per call. On a constrained CM4-class device
running many apps, an app's idle footprint is what matters, and .NET's is a
fraction of CPython's — while staying a managed runtime, so an app is a
single-file `dotnet publish` away from deployment and needs no cross-compilation
toolchain.

For teams already on .NET it is the more useful answer than "rewrite it in Rust":
the declarative surface here is the same shape as pydoover's, so a Python app
ports across mechanically.

## Roadmap

Ported and tested:

1. **`deployment_config` bootstrap** — fetched at startup and kept subscribed, so
   config re-injects live on channel updates, with `AGENT_ID`/`APP_DISPLAY_NAME`
   extraction.
2. **Event subscribe reconnect loop** — `SubscriptionHub`: one stream task per
   channel, aggregate cache seeding (creating missing *own* channels), a
   synthetic `ChannelSync`, exponential-backoff reconnect, sync waiting.
3. **Application event callbacks** — `Subscribe(channel)` plus
   `OnMessageCreateAsync` / `OnMessageUpdateAsync` / `OnAggregateUpdateAsync` /
   `OnOneShotMessageAsync` / `OnChannelSyncAsync` / `OnShutdownAsync`, delivered
   between loop ticks.
4. **Tags runtime** (the `TagsManagerDocker` port) — buffered writes committed
   once per loop, only-if-changed diffing, immediate versus 15-minute periodic log
   buckets, a 3 s/900 s max-age by whether the app is open, live-mode one-shots,
   tag subscriptions, `log_history`.
5. **Diff engine + snowflake IDs** — byte-faithful `apply_diff`/`generate_diff`
   and the snowflake bit layout.
6. **Healthcheck HTTP server** on `HEALTHCHECK_PORT` (49200) — hand-rolled
   HTTP/1.1, 200 `OK` / 503 `ERROR`, healthy after each good loop.
7. **Full `RunOptions` parity** — every pydoover flag and env var.
8. **Message RPCs** — fetch, list, update, one-shots, backdated creates, TURN
   credentials, attachments.
9. **Declarative config** — attribute-driven schema emission with pydoover's
   exact JSON-Schema output (key order, x-positions, int-vs-float), typed
   loading, and the read-merge-write `doover_config.json` export.
10. **Declarative tags + UI** — typed `Tag<T>` handles (live flags, defaults,
    `$tag.app()` references, `log_on` triggers) and UI element classes with
    pydoover's positions (51/52/…) and quirks replicated.
11. **Application runtime** — the typed app base class, the host with its
    `export` subcommand, `ui_state` publishing (the double publish plus
    `$config.app()` resolution, re-publish on schema change), and `ui_cmds`
    dispatch with the RPC-message protocol.
12. **RPC + notifications** — the `dv-rpc` manager over `IChannelBackend`
    (calls with timeouts, acknowledged/deferred statuses, fire-and-forget,
    runtime handler registration, command expiry and audit metadata) and
    `SendNotificationAsync`.
13. **`platform_iface` + `modbus_iface` clients** and the `doover` CLI.
14. **HTTP data client** — the processor-facing subset of pydoover's
    `AsyncDataClient` with gzip request compression, retry-on-5xx, the
    invoking-channel anti-recursion guard, and an `IChannelBackend` impl.
15. **Processor runtime** — the dispatch pipeline (typed `op` events, pre/post
    filters, token upgrade, the `tag_values` self-loop guard, skip semantics),
    the `TagsManagerProcessor` port with the full `LogMode` matrix, invocation
    summaries, and the Lambda bootstrap.
16. **Cross-agent channel access**, **write QoS**, **conditional config
    fields**, **full-width applications**, **platform IO inspection** — the
    pydoover 1.13.0 surface.

Still to port:

1. **Cloud auth beyond bearer tokens** — `~/.doover` profiles and
   refresh-token/OIDC flows (`pydoover/api/auth/`); processors don't need them.
2. **Declarative processor-config authoring** — the `dv_proc_config` schema
   elements (`SubscriptionConfig`/`ScheduleConfig`/`IngestionEndpointConfig`/
   `ExtendedPermissionsConfig`, and inside that last one `DataPermissions` /
   `dd_permissions`). `dv_proc_config` is only *deserialized* at runtime today.
   Also processor-side declarative UI (the docker UI machinery is not yet wired
   into `ui_state` publishing on deployment) and `dv_proc_config.log_level`
   application.
3. **Cloud management surface** — the parts of pydoover's HTTP clients a
   processor never touches: the batch endpoints (reads and pydoover 1.12's batch
   mutations), the whole Control API client (applications, installs, deployments,
   `mint_registry_token`), and ingestion-endpoint management. `Api/DataClient.cs`
   deliberately covers only channels, messages, aggregates, subscription/schedule
   info, connection pings and notifications.
4. **Reports** — `pydoover/reports/` is not ported.

The proto contract, error taxonomy, `data_json` codec, payload validation and
loop lifecycle — the parts that are easy to get subtly wrong — are in place and
covered.

See [PARITY.md](PARITY.md) for the pydoover commit this is synced to and the
deliberate divergences.

## Licence

MIT. See [LICENSE](LICENSE).
