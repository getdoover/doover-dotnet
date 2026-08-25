# Doover for .NET

Write **Doover device applications and cloud processors in C#** — the .NET
counterpart to [`pydoover`](https://github.com/getdoover/pydoover), alongside
[`doover-rs`](https://github.com/getdoover/doover-rs) for Rust.

Device apps talk to the local Doover Device Agent over gRPC to read and write
channels; cloud processors talk HTTP to `data.doover.com`, one event per Lambda
invocation.

## Packages

| Package | What it's for |
|---|---|
| `Doover` | The library: device-agent client, declarative config/tags/UI, app runtime, RPC, cloud data client, processor runtime, platform and modbus sidecar clients |
| `Doover.Protocol` | Generated protobuf/gRPC types. A dependency of `Doover`; reference it directly only for raw proto access |
| `Doover.Lambda` | The AWS Lambda bootstrap for processors — separate so a processor's logic stays testable without an AWS dependency |
| `Doover.Cli` | The `doover` command-line client over the three device sidecars (`dotnet tool install --global Doover.Cli`) |

## A device app

```csharp
using Doover.Config;
using Doover.Docker;
using Doover.Tags;
using Doover.Ui;

public sealed class MyConfig
{
    [Config(Description = "Analog input pin number")]
    public long AiPin { get; set; }
}

public sealed class MyTags : TagsCollection
{
    [Tag(Live = true, DefaultNull = true)]
    public Tag<double> Level { get; private set; } = null!;
}

public sealed class MyUi : UiTree
{
    public MyUi(MyTags tags) =>
        Level = new NumericVariable("Level").WithUnits("%").WithValue(tags.Level);

    public NumericVariable Level { get; }
}

public sealed class MyApp : DooverApplication<MyConfig, MyTags, MyUi>
{
    protected override MyUi BuildUi(MyTags tags) => new(tags);

    protected override async Task MainLoopAsync(DooverContext ctx, CancellationToken ct)
    {
        await Tags.Level.SetAsync(ReadSensor(), ct);
    }
}

// Program.cs
return await DooverHost.RunAsync<MyApp>(args);
```

Every app binary gets a built-in `export` subcommand that writes its
`doover_config.json` schemas without connecting to an agent — byte-identical to
what pydoover would export.

## A cloud processor

```csharp
public sealed class MyProcessor : DooverProcessor
{
    protected override async Task OnMessageCreateAsync(
        ProcessorContext ctx, MessageCreateEvent e, CancellationToken ct)
    {
        ctx.SetTag("last_channel", e.Channel.Name);
    }
}

// Program.cs
await Doover.Lambda.LambdaProcessorHost.RunAsync<MyProcessor>();
```

## Links

- [Source, docs and roadmap](https://github.com/getdoover/doover-dotnet)
- [Parity with pydoover](https://github.com/getdoover/doover-dotnet/blob/main/PARITY.md)
- [Doover documentation](https://docs.doover.com)

MIT licensed.
