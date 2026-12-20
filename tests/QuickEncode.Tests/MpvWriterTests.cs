using System.IO.Pipes;
using System.Reflection;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class MpvWriterTests
{
    [TestMethod]
    public async Task NativeDefaultOwnerStillRequiresExactChildProcess()
    {
        var name = $"qe-test-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(3000)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(MpvPlayer.IsExpectedServer(client, Environment.ProcessId));
        Assert.IsFalse(MpvPlayer.IsExpectedServer(client, -1));
    }

    [TestMethod]
    public async Task ClosedOrCancelledPreviewCannotStartAChild()
    {
        var file = typeof(MpvPlayer).Assembly.Location;
        var absentExe = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.exe");
        using var closed = new MpvPlayer(absentExe);
        closed.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            closed.OpenAsync(1, file, "mov", CancellationToken.None));

        using var cancelled = new MpvPlayer(absentExe);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cancelled.OpenAsync(1, file, "mov", new CancellationToken(true)));
    }

    // Attach an isolated pipe in place of OpenAsync so the real writer runs without a window or mpv.
    private static async Task<Task> StartWriter(MpvPlayer player, NamedPipeServerStream server, string name)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        typeof(MpvPlayer).GetField("_pipe", flags)!.SetValue(player, client);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(3000)).WaitAsync(TimeSpan.FromSeconds(5));
        return (Task)typeof(MpvPlayer).GetMethod("WriteLoop", flags)!.Invoke(player, null)!;
    }

    [TestMethod]
    public async Task CommandsArriveInOrderAcrossSeekAndPause()
    {
        var name = $"qe-test-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var player = new MpvPlayer("unused");
        var writer = await StartWriter(player, server, name);
        player.SetPaused(true);
        player.Seek(TimeSpan.FromSeconds(2.5), true);
        player.SetPaused(false);
        using var reader = new StreamReader(server);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(MpvIpc.Command(1, "set_property", "pause", true).TrimEnd(), await reader.ReadLineAsync(timeout.Token));
        Assert.AreEqual(MpvIpc.Command(2, "seek", 2.5, "absolute+exact").TrimEnd(), await reader.ReadLineAsync(timeout.Token));
        Assert.AreEqual(MpvIpc.Command(3, "set_property", "pause", false).TrimEnd(), await reader.ReadLineAsync(timeout.Token));
        player.Dispose();
        await writer.WaitAsync(timeout.Token);
    }

    [TestMethod]
    public async Task DisposeCancelsWriteWhenPeerStopsReading()
    {
        var name = $"qe-test-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1024, 1024);
        using var player = new MpvPlayer("unused");
        var writer = await StartWriter(player, server, name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Task.Run(() => player.Send("loadfile", new string('x', 512 * 1024))).WaitAsync(timeout.Token);
        Assert.AreEqual(1, await server.ReadAsync(new byte[1], timeout.Token));
        await Task.Run(player.Dispose).WaitAsync(timeout.Token);
        await writer.WaitAsync(timeout.Token);
    }
}
