using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// (b) A reload that fails, out of memory included, keeps the index in use, is counted, and never ends the host
/// (mm-lookup-reload-fix). On 6ffc09b an OutOfMemoryException escaped ExecuteAsync and StopHost ended the process.
/// </summary>
public sealed class LookupReloadFailureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lookup-fail-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(typeof(OutOfMemoryException))]
    [InlineData(typeof(InsufficientExecutionStackException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(InvalidOperationException))]
    public void A_reload_that_throws_keeps_the_index_in_use_and_is_counted(Type kind)
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var good = new LookupSource(Options.Create(new LookupOptions { IndexDirectory = _dir }), NullLogger<LookupSource>.Instance);
        Assert.True(good.Reload());
        var failing = new LookupSource(Options.Create(new LookupOptions { IndexDirectory = _dir }), NullLogger<LookupSource>.Instance)
        {
            Loader = (dir, previous) => FirstThen(previous, dir, kind),
        };
        Assert.True(failing.Reload());
        var inUse = failing.Current;

        Assert.False(failing.Reload());
        Assert.False(failing.Reload());

        Assert.Same(inUse, failing.Current);
        Assert.Equal(2, failing.FailedReloads);
        Assert.Contains(failing.Current.Find("one/Lib")!.Symbols, s => s.Name == "Alpha");
    }

    /// <summary>The hosted service, under the default StopHost behaviour, stays up through failing reloads.</summary>
    [Fact]
    public async Task An_out_of_memory_reload_does_not_stop_the_host()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var source = new LookupSource(Options.Create(new LookupOptions { IndexDirectory = _dir }), NullLogger<LookupSource>.Instance)
        {
            Loader = (_, _) => throw new OutOfMemoryException(),
        };
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);
        builder.Services.AddHostedService(_ => source);
        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (source.FailedReloads == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(500);

        Assert.Equal(1, source.FailedReloads);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.Empty(source.Current.Repos);
        await host.StopAsync();
    }

    /// <summary>(c) The read core: exactly the length, returned without a copy; a byte more or a byte less is refused.</summary>
    [Fact]
    public void ReadExactly_returns_one_array_and_refuses_growth_and_shrinkage()
    {
        var data = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        Assert.Equal(data, TableFileIo.ReadExactly(new Trickle(data), data.Length));
        Assert.Equal("changed while read",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFileIo.ReadExactly(new Trickle(data), data.Length - 1)).Message);
        Assert.Equal("changed while read",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFileIo.ReadExactly(new Trickle(data), data.Length + 1)).Message);
        Assert.Empty(TableFileIo.ReadExactly(new Trickle([]), 0));
        Assert.Equal("changed while read",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFileIo.ReadExactly(new Trickle([1]), 0)).Message);
    }

    private static LookupShard.LookupIndex FirstThen(LookupShard.LookupIndex previous, string dir, Type kind)
    {
        if (previous.Repos.Count == 0) return LookupShard.LookupIndex.Load(dir, previous);
        throw (Exception)Activator.CreateInstance(kind)!;
    }

    /// <summary>A stream that hands out at most 7 bytes a call, as a slow file read might.</summary>
    private sealed class Trickle(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 7));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 7)]);
    }
}
