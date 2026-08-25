# Parity with pydoover

doover-dotnet is a port of [`pydoover`](https://github.com/getdoover/pydoover),
alongside [`doover-rs`](https://github.com/getdoover/doover-rs). This file records
**how far the port has caught up**, so the next sync knows exactly where to start
reading pydoover's history from instead of guessing at dates.

Keep it accurate — the diff base below is what a sync reads first, and it rewrites
this file when it finishes.

## Synced to

| | |
|---|---|
| pydoover commit | `13fc89e` (branch `feat/do-current-sensing`) |
| pydoover version | 1.14.0 |
| Date of sync | 2026-08-25 |

Note the base is **one commit ahead of `origin/main`** (`4fa3e74`, version
1.13.0): `701b7d1` "Add digital output current sensing to the platform interface"
was already in the working tree the protos were vendored from, so
`platform_iface.proto`'s `getDOCurrent` and
[`PlatformClient.FetchDoCurrentAsync`](src/Doover/Docker/PlatformClient.cs) are
ported here while doover-rs is still at `4fa3e74` and does not have them. If that
branch is rebased or dropped before merging, re-vendor and drop the method.

The vendored protos under `protos/` are otherwise verbatim copies of
`pydoover/protos/*.proto` — see [Vendored protos](#vendored-protos).

## Vendored protos

Each vendored `.proto` carries exactly **one** added line:

```proto
option csharp_namespace = "Doover.Protocol.Dda";
```

protoc has no command-line equivalent for it, and without it the generated types
land in bare top-level namespaces (`DeviceAgent`, `PlatformIface`, …) that a
consuming project would collide with. `scripts/vendor-protos.py` re-vendors from a
pydoover checkout and re-injects the line, so a re-vendor produces no diff unless
pydoover actually changed:

```sh
./scripts/vendor-protos.py ../pydoover
git diff protos/
```

CI runs that check when a pydoover checkout is available beside this one.

The C# namespaces are `Doover.Protocol.Dda` / `.Platform` / `.Modbus` / `.Health`.
`Dda` rather than `DeviceAgent` because the generated service class is already
called `deviceAgent`, and a type nested inside a namespace of the same name is
needlessly awkward to reference.

## Deliberate divergences

Things pydoover does that doover-dotnet intentionally does **not** copy, so a
future sync doesn't "fix" them back.

### Where the language does the work

- **`RPCManager.register_handlers` static attribute resolution** (pydoover
  `f22d470`) — pydoover has to avoid triggering `@property` getters while scanning
  an object for decorated handlers. Handlers are registered explicitly here, so
  there is nothing to scan and no accessor to trip.
- **Runtime type validation** on `Notification` fields (pydoover raises
  `TypeError` for a non-`str` message/title/topic) — the compiler covers these.
  Only the checks types can't make survive, in `Notification.Validate`.
- **`ModbusInterface._parse_register_output` wrapping in `list()`** (pydoover
  `35081cd`) — a protobuf repeated field is not a Python `list`, so pydoover's
  documented return type was a lie. The generated C# field is already a real
  collection.
- **`Schema.name` vs `Schema._schema_name`** (pydoover `9584701`) — pydoover had
  to move the schema title off `cls.name` because a config element *named* `name`
  would shadow it as a class attribute. `SchemaModel.Title` was always a distinct
  property, so there is nothing to collide.
- **`platform_iface` attached to `Tags`/`UI` before `setup()`** (pydoover
  `51d436f`) — pydoover binds the handle late because its runner rebinds
  `app.config`, which can leave Tags/UI holding a stale instance, and because Tags
  and UI are separate objects with their own `setup()`. Here the app owns its
  `PlatformClient` directly and the UI is built once by `BuildUi`, so there is no
  second object to keep fresh and no rebinding to go stale.
- **`ui.Application`'s `full_width` kwarg** (pydoover `6394c84`,
  `ui/submodule.py`) — `ui.Application` is deliberately not ported at all: the
  root `uiApplication` node comes from `UiTree.ToSchema`, which *does* emit
  `fullWidth`. Only the non-declarative element is missing, not the behaviour.
- **pydoover's `BooleanParameter`** — its constructor raises
  `NotImplementedError` ("boolean parameter not implemented in doover site"), so
  there is nothing to port.

### Where the API shape differs

- **A conditional config field is nullable, or `Required`.** pydoover leaves an
  inactive `show_if` element as `NotSet` and raises only if you read it; a C#
  property always holds something. So a conditional field is declared nullable
  (reading `null` when inactive) and adds `[Config(Required = true)]` if it must
  still be demanded while active. The emitted schema is identical either way.
- **`Condition` names its controller by `x-name`, never by element identity.**
  pydoover's `config.equal()` accepts the `ConfigElement` object and resolves it
  back to a name by scanning for identity; there is no such object graph here.
  `[Config(ShowIf = nameof(Other), ShowIfValue = …)]` takes the sibling's
  *property* and the reflection resolves it to that property's config key, so a
  `Name = "…"` override still lines up.
- **Reading a tag is explicit about "unset".** pydoover's `tag.get()` returns
  `None` and doover-rs returns `Option<T>`; C# has no such type for an
  unconstrained `T`, and returning `default(T)` would turn "never set" into
  `0.0`. `Tag<T>` exposes `TryGet`, `GetOr` and `GetJson` instead.
- **A pre-epoch snowflake throws instead of wrapping.** pydoover's
  `generate_snowflake_id_at` subtracts the doover epoch in signed arithmetic, so a
  time before 2025-01-01 yields a negative id that protobuf then refuses to put in
  a `uint64` field — wrong, but loud. The same subtraction here is unsigned and
  would wrap to a huge valid-looking id, quietly turning a `--before` bound into
  one above every real message. `Snowflake.GenerateAt` rejects the timestamp at the
  source. doover-rs has the same unguarded subtraction (`snowflake.rs:70`), so this
  is a divergence from both ports rather than a parity regression.
- **`log_on=` triggers are typed attributes, not a string grammar.** pydoover
  passes descriptor objects and doover-rs parses an attribute grammar in a proc
  macro; C# attributes take constructor arguments, so each trigger is its own
  attribute (`[LogOnCross(100.0, Deadband = 4.0)]`, `[LogOnAnyChange]`, …),
  repeatable on one property. Trigger/type mismatches throw when the collection is
  constructed, which is pydoover's declaration-time `TypeError` at the same point
  in the program's life.
- **The declarative layer is reflection, not codegen.** doover-rs derives its
  schema at compile time; here it is read from attributes at startup and at
  `export`. A malformed declaration therefore surfaces as an exception on the
  first schema build rather than as a compile error — every such check throws
  eagerly and names the property.
- **Type names that would collide with the framework are prefixed.** `AppContext`
  → `DooverContext`, `ui.Range` → `UiRange`, the well-known channel constants →
  `DooverChannels`, and pydoover's `RPCError` → `RpcFaultException` (Grpc.Core
  already has an `RpcException`). Each of the originals is ambiguous against a type
  in a namespace every C# file imports by default.
- **`suppress_response` is set by the `IChannelBackend` implementation itself**,
  not left to callers. The interface method returns nothing, so the echoed
  aggregate is always discarded; pydoover arrives at the same place by having
  `TagsManagerProcessor` pass `suppress_response=True` at its one call site.
- **`NotificationSeverity` on the wire stays an integer** in the notification
  payload, matching pydoover: the server has a hand-written deserialiser for
  severity that takes either form. `NotificationType` has no such deserialiser, so
  it goes by name.
- **Stream keepalive is one handler setting, not per-call channel options.** The
  DDA channel pings while idle and carries both unary calls and event streams;
  pydoover needs a separate `_STREAM_CHANNEL_OPTIONS` channel per stream. The
  sidecar clients do get a dedicated `SharedGrpcChannel.CreateStreamChannel` with
  pydoover's 60 s cadence — see the comment there for its coupling to
  doover-platform-interface's 30 s ping floor.
- **A cancelled subscription throws `OperationCanceledException`.** gRPC reports a
  client cancellation as a `Cancelled` status; a .NET caller awaiting a cancellable
  `IAsyncEnumerable` expects the cancellation exception. Everything else from a
  stream still surfaces as a `StatusException`.

### Where doover-dotnet follows pydoover and doover-rs does not

- **`TestComms` updates the connection flags.** pydoover routes every response
  through `process_response`, which updates `is_dda_available` / `is_dda_online`;
  doover-rs' `test_comms` skips the header check. That matters because the probe's
  whole purpose is to populate those flags — the startup readiness loop and the
  CLI's `get_is_dda_*` commands make the call precisely for them. Caught by
  `DeviceAgentIntegrationTests.TestCommsEchoesAndUpdatesTheConnectionFlags`.
- **An event with no handler is skipped before the token upgrade.** pydoover
  compares method identity to decide whether a handler exists and skips
  `no_handler` before any API call; doover-rs cannot reflect on overrides, so it
  upgrades the token first and detects the skip afterwards. C# can compare
  `DeclaringType`, so the skip happens where pydoover puts it.
- **`getDOCurrent`** — see [Synced to](#synced-to).

### Known gaps carried over from doover-rs

- **`dv_proc_config.log_level` / `log_overrides`** are parsed but not applied to
  the logger factory.
- **The processor's on-deployment `publish_ui_schema` auto-publish** and the
  `ui_manager`/`rpc` event hooks are not run; `ProcessorContext.PublishUiSchemaAsync`
  is available for publishing by hand from the deployment handler.
- **`ping_connection`'s public IP** — pydoover resolves it via
  checkip.amazonaws.com; this client sends `null` rather than making an unrelated
  outbound call from a Lambda.

## Not ported yet

See the "Still to port" list in [`README.md`](README.md#roadmap). Short version:
cloud auth beyond bearer tokens, declarative processor-config authoring
(`dv_proc_config` schema elements — which is where `DataPermissions` /
`dd_permissions` would land), the cloud management surface (batch endpoints, the
Control API, ingestion-endpoint management), and `pydoover/reports/`.

Changes already in pydoover that land inside those gaps, so they are waiting on
the gap rather than on themselves:

- **Batch message/aggregate mutations** (pydoover `aac87e1`):
  `BatchMutationItem` / `BatchMutationResult` / `BatchMutationResponse`,
  `MAX_BATCH_MUTATIONS = 50`, and `batch_{create,update,delete}_messages` /
  `batch_update_aggregates`. `Api/DataClient.cs` has never carried the batch
  surface — the batch *read* endpoints are also absent — so these are a new leaf on
  a missing tree.
- **`ControlClient.mint_registry_token`** (pydoover `9668ad3`) —
  `POST /applications/{id}/registry_token/`, returning short-lived `docker login`
  credentials scoped to one application's image. There is no Control API client
  here at all.
- **`origin` on `put_ingestion_endpoint`** (pydoover `b44f365`) — names the
  external system allowed to complete an ingestion's unauthenticated setup
  handshake. Ingestion endpoints are not managed here.
- **Report-generator failed state and log capture** (pydoover `647c91e`,
  `9ec240e`) — `pydoover/reports/` is not ported.

## Regenerating the fixtures

The compatibility fixtures in `tests/Doover.Tests/Fixtures/Compat/` are produced
by running pydoover, and are shared verbatim with doover-rs
(`doover-rs/tests/compat/fixtures/`). They are **not** hand-written expectations:
regenerate them with doover-rs' generator scripts and review the diff.

```sh
(cd ../doover-rs && python3 scripts/gen_compat_fixtures.py \
  && python3 scripts/gen_ui_element_fixtures.py \
  && python3 scripts/gen_config_schema_fixtures.py \
  && python3 scripts/gen_log_trigger_fixtures.py)
cp ../doover-rs/tests/compat/fixtures/*.json tests/Doover.Tests/Fixtures/Compat/
```

`float_reprs.json` is the one fixture that is *not* shared with doover-rs: .NET's
shortest round-trip float format agrees with CPython on the digits but not on the
scientific-notation threshold, so `PythonJson.PythonFloat` ports CPython's rule and
this fixture is the differential check on it. Regenerate it with:

```sh
./scripts/gen-float-repr-fixture.py
```

`tests/Doover.Tests/Fixtures/analog_level_sensor_doover_config.json` is a
byte-exact copy of the `analog-level-sensor` app's checked-in
`doover_config.json`; replacing it is a deliberate, reviewed act.
