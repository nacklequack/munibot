using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Munibot;

public sealed record DoorPackage(string Schema, byte[] Mesh, float[] Scale, string[] Faces, Guid[] Materials,
    byte[] Display, string DisplayPngSha256);
public sealed record DoorBuild(Guid Bot, Guid Provider, string Region, float[] Position, int Revision,
    byte[] Package, Dictionary<string, byte[]> Kit)
{
    public string Name => $"Munibase Motel v{Revision}";
    public string PackageHash => Hash(Package);
    public string KitHash => Hash(System.Text.Encoding.UTF8.GetBytes(string.Concat(Kit.OrderBy(x => x.Key, StringComparer.Ordinal)
        .Select(x => x.Key + ":" + Hash(x.Value) + "\n"))));
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
}
public sealed record DoorQuote(Guid Id, Guid Bot, Guid Provider, int Revision, string PackageHash, string KitHash,
    int MeshFee, int DisplayFee, [property: JsonRequired] DateTimeOffset? Expires);
public sealed record DoorResult(Guid Id, Guid Provider, string Name, Guid Item, Guid Asset, Guid DeliveredItem, bool Returned);

public sealed record MotelApproval(Guid Provider, string PackageHash, string KitHash, float X, float Y, float Z)
{
    internal DoorPackage Validate(DoorBuild build, Guid avatar)
    {
        if (Provider == Guid.Empty || build.Provider != Provider || build.Bot != avatar || avatar == Guid.Empty ||
            build.Region != "Thornmere" || build.Revision is < 1 or > 9999 ||
            build.Position is not [>= 0 and < 256, >= 0 and < 256, > 0 and <= 4096] ||
            !(X is >= 1 and <= 255 && Y is >= 1 and <= 255 && Z is >= 2 and <= 4094) ||
            build.Package is not { Length: > 0 and <= 2097152 } || build.PackageHash != PackageHash ||
            build.Kit is not { Count: 9 } || !Names.All(n => build.Kit.TryGetValue(n, out var file) &&
                file is { Length: > 0 and <= TaskInventoryContent.MaxSourceBytes }) || build.KitHash != KitHash)
            throw new InvalidDataException("Check the approved Thornmere release and assembly location.");
        var dx = build.Position[0] - X;
        var dy = build.Position[1] - Y;
        var dz = build.Position[2] - Z;
        if (dx*dx + dy*dy + dz*dz is < 4 or > 36)
            throw new InvalidDataException("The assembly location must be two to six metres from the provider.");
        var p = JsonSerializer.Deserialize<DoorPackage>(build.Package, JsonSerializerOptions.Web);
        if (p is not { Schema: "thornmere/1", Mesh.Length: > 0 and <= 1048576, Display.Length: > 0 and <= 1048576,
                Scale: [> .1755f and < .1775f, > 1.3995f and < 1.4015f, > 2.68395f and < 2.68595f],
                Materials.Length: 8, Faces.Length: 8 } || p.Materials[0] != Guid.Empty ||
            p.Materials.Skip(1).Contains(Guid.Empty) || !p.Faces.SequenceEqual(
                ["00 Address", "01 Ruler", "02 Inlay", "03 Lamps", "04 Hardware", "05 Reader", "06 Backing", "07 Paint"]))
            throw new InvalidDataException("Invalid closed-door mesh.");
        return p;
    }

    internal static readonly string[] Names = ["Managed object config", "Munibase rental", "meter.config", "settings",
        "munibase-door.lsl", "munibase-door-access.lsl", "munibase-rental-meter.lsl",
        "munibase-managed-object-deploy.lsl", "munibase-rental-fixture.lsl"];
}

public interface IMotelGrid
{
    Guid Avatar { get; }
    Task<(int Mesh, int Display)> PricesAsync(DoorPackage package, Guid id, CancellationToken ct);
    Task<DoorResult> BuildAsync(DoorBuild build, DoorPackage package, DoorQuote quote, MotelApproval approval, CancellationToken ct);
}

public sealed class ManagedMotel(IMotelGrid grid, IConfiguration configuration)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private (DoorBuild Build, DoorQuote Quote, MotelApproval Approval)? pending;

    private MotelApproval Approval() => configuration.GetSection("ManagedMotel").Get<MotelApproval>()
        ?? throw new InvalidOperationException("Managed motel builds are disabled.");

    public async Task<DoorQuote> QuoteAsync(DoorBuild build, CancellationToken ct)
    {
        if (!await gate.WaitAsync(0, ct)) throw new InvalidOperationException();
        try
        {
            var approval = Approval();
            var package = approval.Validate(build, grid.Avatar);
            var id = Guid.NewGuid();
            var fees = await grid.PricesAsync(package, id, ct);
            if (fees.Mesh < 0 || fees.Display < 0) throw new InvalidDataException();
            var quote = new DoorQuote(id, build.Bot, build.Provider, build.Revision, build.PackageHash,
                build.KitHash, fees.Mesh, fees.Display, null);
            pending = (build, quote, approval);
            return quote;
        }
        finally { gate.Release(); }
    }

    private bool Matches(DoorQuote quote) =>
        pending is { } job && job.Quote == quote && job.Approval == Approval() && grid.Avatar == quote.Bot;

    public async Task<bool> IsCurrentAsync(DoorQuote quote, CancellationToken ct)
    {
        if (!await gate.WaitAsync(0, ct)) throw new InvalidOperationException();
        try { return Matches(quote); }
        finally { gate.Release(); }
    }

    public async Task<DoorResult> AssembleAsync(DoorQuote approved, CancellationToken ct)
    {
        if (!await gate.WaitAsync(0, ct)) throw new InvalidOperationException();
        try
        {
            if (pending is not { } job || !Matches(approved))
                throw new InvalidOperationException("Review a fresh quote.");
            var package = job.Approval.Validate(job.Build, grid.Avatar);
            // Consume before any grid write. Lost replies and restarts cannot replay the purchase.
            pending = null;
            return await grid.BuildAsync(job.Build, package, approved, job.Approval, ct);
        }
        finally { gate.Release(); }
    }
}

public static class ManagedMotelEndpoints
{
    public const string Prefix = "/api/managed-motel";
    public static void MapManagedMotel(this WebApplication app)
    {
        // The session starts after route registration. Every simulator uses the SDK's
        // process-wide seed list, including destinations reached by teleport.
        if (app.Configuration.GetSection("ManagedMotel").Exists())
            MotelUpload.RegisterMaterialCapability();

        app.MapPost(Prefix + "/quote", (DoorBuild build, ManagedMotel service, CancellationToken ct) =>
            Run(() => service.QuoteAsync(build, ct)))
            .WithMetadata(new RequestSizeLimitAttribute(4 * 1024 * 1024))
            .RequireMunibotScope(AuthScopes.ManagedMotel);
        app.MapPost(Prefix + "/check", (DoorQuote quote, ManagedMotel service, CancellationToken ct) =>
            Run(() => service.IsCurrentAsync(quote, ct)))
            .RequireMunibotScope(AuthScopes.ManagedMotel);
        app.MapPost(Prefix + "/assemble", (DoorQuote quote, ManagedMotel service, CancellationToken ct) =>
            Run(() => service.AssembleAsync(quote, ct)))
            .RequireMunibotScope(AuthScopes.ManagedMotel);
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (Exception) { return Results.Conflict(new { error = "Inspect the release, provider and bot inventory before trying again." }); }
    }
}
