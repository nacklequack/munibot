using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using Xunit;

namespace Munibot.Tests;

[CollectionDefinition("Motel simulator capabilities", DisableParallelization = true)]
public sealed class MotelCapabilitiesCollection;

[Collection("Motel simulator capabilities")]
public sealed class ManagedMotelTests
{
    private sealed class Grid : IMotelGrid
    {
        public Guid Avatar { get; set; } = Guid.NewGuid();
        public int Writes;
        public bool Fail;
        public Task<(int Mesh, int Display)> PricesAsync(DoorPackage package, Guid id, CancellationToken ct)
            => Task.FromResult((11, 0));
        public async Task<DoorResult> BuildAsync(DoorBuild build, DoorPackage package, DoorQuote quote,
            MotelApproval approval, CancellationToken ct)
        {
            Interlocked.Increment(ref Writes);
            await Task.Yield();
            if (Fail) throw new TimeoutException();
            return new(quote.Id, build.Provider, build.Name, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
        }
    }

    private readonly Grid grid = new();
    private readonly DoorBuild request;
    private readonly IConfiguration settings;
    private readonly ManagedMotel service;

    public ManagedMotelTests()
    {
        var package = new DoorPackage("thornmere/1", [1], [.1765f, 1.4005f, 2.68495f],
            ["00 Address","01 Ruler","02 Inlay","03 Lamps","04 Hardware","05 Reader","06 Backing","07 Paint"],
            [Guid.Empty, .. Enumerable.Range(0, 7).Select(_ => Guid.NewGuid())], [1], "sample");
        request = new(grid.Avatar, Guid.NewGuid(), "Thornmere", [20, 20, 25], 1,
            JsonSerializer.SerializeToUtf8Bytes(package), MotelApproval.Names.ToDictionary(n => n, _ => new byte[] { 1 }));
        settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ManagedMotel:Provider"] = request.Provider.ToString(),
            ["ManagedMotel:PackageHash"] = request.PackageHash,
            ["ManagedMotel:KitHash"] = request.KitHash,
            ["ManagedMotel:X"] = "20", ["ManagedMotel:Y"] = "23", ["ManagedMotel:Z"] = "25"
        }).Build();
        service = new(grid, settings);
    }

    [Fact]
    public void StayAtTheWorkSpotWhenThePadIsNearButTheProviderIsAcrossTheRoom()
    {
        var start = new Vector3(111, 112, 31);
        var rack = new Vector3(101.8f, 102.5f, 32.25f);
        var pad = new Vector3(106.8f, 105.5f, 32.25f);

        Assert.True(SecondLifeBotSession.InInventoryRange(true, start, rack, pad));
        Assert.False(SecondLifeBotSession.InInventoryRange(false, start, rack, pad));
        Assert.False(SecondLifeBotSession.InInventoryRange(true, start, rack, null));
    }

    [Fact]
    public void CheckThreeDimensionalRangeAtBothWorkLocations()
    {
        var rack = new Vector3(15, 20, 25);
        var pad = new Vector3(20, 20, 25);
        Assert.True(SecondLifeBotSession.InInventoryRange(true, new(20, 20, 33), rack, pad));
        Assert.False(SecondLifeBotSession.InInventoryRange(true, new(20, 20, 33.01f), rack, pad));
        Assert.True(SecondLifeBotSession.InInventoryRange(true, new(7, 20, 25), rack, pad));
        Assert.True(SecondLifeBotSession.InInventoryRange(true, new(7, 20, 25), rack, null));
        Assert.False(SecondLifeBotSession.InInventoryRange(false, rack, rack, pad));
        Assert.False(SecondLifeBotSession.InInventoryRange(true, new(float.NaN, 20, 25), rack, pad));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ConfiguredServiceRequestsMaterialsBeforeLogin(bool enabled, bool sdkAlreadyRequestsMaterials)
    {
        var original = Caps.AllCapabilities;
        try
        {
            Caps.AllCapabilities = new OSDArray(original.Where(c => c.AsString() != "ModifyMaterialParams").ToList());
            if (sdkAlreadyRequestsMaterials) Caps.AllCapabilities.Add("ModifyMaterialParams");
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.Sources.Clear();
            if (enabled) builder.Configuration.AddConfiguration(settings);
            builder.Services.AddSingleton(service);
            await using var app = builder.Build();
            app.MapManagedMotel();
            var requested = Caps.AllCapabilities.Select(c => c.AsString()).ToArray();
            Assert.Single(requested, name => name == "NewFileAgentInventory");
            if (enabled) Assert.Single(requested, name => name == "ModifyMaterialParams");
            else Assert.DoesNotContain("ModifyMaterialParams", requested);
        }
        finally { Caps.AllCapabilities = original; }
    }

    [Fact]
    public void CheckMaterialServiceOnEachSimulatorAndNeverDiscloseItsUrl()
    {
        var accepted = new Uri("https://sim.invalid/temporary");
        var cap = MotelUpload.RequireMaterialCapability(name =>
            name == "ModifyMaterialParams" ? accepted : null);
        Assert.Equal(accepted, cap);
        foreach (var refused in new Uri?[] { null, new("/temporary", UriKind.Relative),
                     new("http://sim.invalid/temporary"), new("https://user@sim.invalid/temporary") })
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                MotelUpload.RequireMaterialCapability(_ => refused));
            Assert.Contains("ModifyMaterialParams", error.Message);
            Assert.DoesNotContain("temporary", error.Message);
        }
    }

    [Fact]
    public async Task OnlyLatestExactQuoteMayBeSpentOnceRegardlessOfAge()
    {
        var older = await service.QuoteAsync(request, default);
        var quote = await service.QuoteAsync(request, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(older, default));
        Assert.Equal(0, grid.Writes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(quote with { MeshFee = 0 }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(quote with { Provider = Guid.NewGuid() }, default));
        Assert.Null(quote.Expires);
        Assert.False(await service.IsCurrentAsync(older, default));
        Assert.False(await service.IsCurrentAsync(quote with { DisplayFee = 5 }, default));
        Assert.False(await service.IsCurrentAsync(quote with { Expires = DateTimeOffset.UtcNow }, default));
        Assert.True(await service.IsCurrentAsync(quote, default));
        Assert.Equal(0, grid.Writes);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try { await service.AssembleAsync(quote, default); return true; }
            catch (InvalidOperationException) { return false; }
        }));
        Assert.Single(outcomes, x => x);
        Assert.False(await service.IsCurrentAsync(quote, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(quote, default));
        Assert.Equal(1, grid.Writes);
    }

    [Fact]
    public async Task NeverRetryAnAmbiguousPurchase()
    {
        var quote = await service.QuoteAsync(request, default);
        grid.Fail = true;
        await Assert.ThrowsAsync<TimeoutException>(() => service.AssembleAsync(quote, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(quote, default));
        Assert.Equal(1, grid.Writes);
    }

    [Fact]
    public async Task RejectsUnapprovedPackageProviderAgentAndChangedScript()
    {
        foreach (var bad in new[] { request with { Provider = Guid.NewGuid() }, request with { Bot = Guid.NewGuid() },
            request with { Region = "Other" }, request with { Position = [20, 23, 25] }, request with { Package = [1] } })
            await Assert.ThrowsAsync<InvalidDataException>(() => service.QuoteAsync(bad, default));
        var quote = await service.QuoteAsync(request, default);
        request.Kit["munibase-door.lsl"] = [2];
        await Assert.ThrowsAsync<InvalidDataException>(() => service.AssembleAsync(quote, default));
        Assert.Equal(0, grid.Writes);
    }

    [Fact]
    public async Task RequireBothIntegerQuotesAndRejectChangedPrices()
    {
        var price = new OSDMap { ["state"] = "upload", ["uploader"] = "https://test.invalid/upload" };
        Assert.Throws<InvalidDataException>(() => MotelUpload.ReadQuote(price));
        price["upload_price"] = "0";
        Assert.Throws<InvalidDataException>(() => MotelUpload.ReadQuote(price));
        price["upload_price"] = 0;
        var free = MotelUpload.ReadQuote(price);
        var quote = await service.QuoteAsync(request, default);
        MotelUpload.RequirePrice(new(free with { Fee = 11 }, free), quote);
        Assert.Throws<InvalidOperationException>(() => MotelUpload.RequirePrice(new(free, free), quote));
        Assert.Throws<InvalidOperationException>(() => MotelUpload.RequirePrice(new(free with { Fee = 11 }, free with { Fee = 1 }), quote));
        Assert.Throws<InvalidOperationException>(() => MotelUpload.RequirePrice(new(free, free with { Fee = 11 }), quote));
    }

    [Theory]
    [InlineData("/api/managed-motel/quote")]
    [InlineData("/api/managed-motel/check")]
    [InlineData("/API/MANAGED-MOTEL/assemble/")]
    public void AnonymousDevelopmentNeverEnablesAssembly(string path)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Path = path;
        Assert.False(MunibotAuthentication.TryAuthenticate(http, new BotConfig(), out _));
    }

    [Fact]
    public async Task ChangingThePadInvalidatesApprovalAndARebootForgetsIt()
    {
        var quote = await service.QuoteAsync(request, default);
        settings["ManagedMotel:X"] = "21";
        Assert.False(await service.IsCurrentAsync(quote, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AssembleAsync(quote, default));
        settings["ManagedMotel:X"] = "20";
        var restarted = new ManagedMotel(grid, settings);
        Assert.False(await restarted.IsCurrentAsync(quote, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AssembleAsync(quote, default));
        Assert.Equal(0, grid.Writes);
    }

    [Fact]
    public void UploadUsesOneConvexInstanceWithEightFacesAndNoExtraTextures()
    {
        var package = JsonSerializer.Deserialize<DoorPackage>(request.Package)!;
        var resources = MotelUpload.Resources(package);
        var instance = Assert.IsType<OSDMap>(Assert.Single((OSDArray)resources["instance_list"]));
        Assert.Equal(2, instance["physics_shape_type"].AsInteger());
        Assert.Equal(8, ((OSDArray)instance["face_list"]).Count);
        Assert.Equal(package.Mesh, Assert.Single((OSDArray)resources["mesh_list"]).AsBinary());
        Assert.Empty((OSDArray)resources["texture_list"]);
    }

    [Fact]
    public async Task AssemblyIsNotGrantedByInventoryOrTexturePermissions()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new BotConfig { Tokens = [
            new() { Id = "stock", Value = "test-stock", Scopes = [AuthScopes.InventoryRez, AuthScopes.TextureUpload, AuthScopes.TaskInventoryWrite] },
            new() { Id = "assembly", Value = "test-build", Scopes = [AuthScopes.ManagedMotel] }] });
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        app.MapManagedMotel();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        const string url = "/api/managed-motel/quote";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(url, request)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Munibot-Token", "test-stock");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync(url, request)).StatusCode);
        const string check = "/api/managed-motel/check";
        var restricted = await service.QuoteAsync(request, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync(check, restricted)).StatusCode);
        http.DefaultRequestHeaders.Clear();
        http.DefaultRequestHeaders.Add("X-Munibot-Token", "test-build");
        var quote = await (await http.PostAsJsonAsync(url, request)).Content.ReadFromJsonAsync<DoorQuote>();
        Assert.NotNull(quote);
        Assert.Null(quote.Expires);
        Assert.True(await (await http.PostAsJsonAsync(check, quote)).Content.ReadFromJsonAsync<bool>());
        Assert.Equal(0, grid.Writes);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/api/managed-motel/assemble", quote)).StatusCode);
        Assert.False(await (await http.PostAsJsonAsync(check, quote)).Content.ReadFromJsonAsync<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("/api/managed-motel/assemble", quote)).StatusCode);
        Assert.Equal(1, grid.Writes);
    }
}
