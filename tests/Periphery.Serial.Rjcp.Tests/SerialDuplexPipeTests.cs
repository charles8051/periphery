namespace Periphery.Serial.Rjcp.Tests;

/// <summary>
/// Exercises <see cref="SerialDuplexPipe"/>'s background read pump against a
/// <see cref="FakeSerialStream"/>. No hardware, no mocking — the pump is driven by a stream
/// that fails on demand.
/// </summary>
public class SerialDuplexPipeTests
{
    private static CancellationToken Token(int ms = 2000) =>
        new CancellationTokenSource(ms).Token;

    [Fact]
    public async Task ReadPump_PortFailsMidSession_PropagatesOriginalExceptionToReader()
    {
        var failure = new UnauthorizedAccessException("Access to the port is denied.");
        var stream = new FakeSerialStream(new byte[] { 0x01, 0x02, 0x03 });
        await using var pipe = new SerialDuplexPipe(stream);

        // The bytes that arrived before the failure still come through.
        var read = await pipe.Input.ReadAsync(Token());
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, System.Buffers.BuffersExtensions.ToArray(read.Buffer));
        pipe.Input.AdvanceTo(read.Buffer.End);

        stream.Fail(failure);

        var thrown = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => pipe.Input.ReadAsync(Token()).AsTask());
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task ReadPump_FirstReadThrows_PropagatesRatherThanLookingLikeEndOfStream()
    {
        var failure = new IOException("The device is not connected.");
        var stream = new FakeSerialStream();
        stream.Fail(failure);

        await using var pipe = new SerialDuplexPipe(stream);

        var thrown = await Assert.ThrowsAsync<IOException>(() => pipe.Input.ReadAsync(Token()).AsTask());
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task ReadPump_Cancelled_CompletesCleanlyWithNoException()
    {
        var stream = new FakeSerialStream();
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        // DisposeAsync cancels the pump and waits for it; a deliberate shutdown must not
        // surface as a failure on either side.
        await pipe.DisposeAsync();

        var read = await pipe.Input.ReadAsync(Token());

        Assert.True(read.IsCompleted);
        Assert.Equal(0, read.Buffer.Length);
    }

    [Fact]
    public async Task ReadPump_DriverCancelsItsOwnReadDuringShutdown_StillReportsTheFailure()
    {
        // A driver aborting a read for its own reasons at the same moment DisposeAsync runs
        // must not be filed as a clean shutdown just because our token happens to be
        // cancelled too.
        using var deviceCts = new CancellationTokenSource();
        deviceCts.Cancel();
        var failure = new OperationCanceledException(
            "The read was aborted by the driver.", deviceCts.Token);

        var stream = new FakeSerialStream { FailOnCancellation = failure };
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        await pipe.DisposeAsync();

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(
            () => pipe.Input.ReadAsync(Token()).AsTask());
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_IsIdempotent()
    {
        var stream = new FakeSerialStream();
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        await pipe.DisposeAsync();
        // Must not throw ObjectDisposedException from re-cancelling an already-disposed _cts.
        await pipe.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WhenInputIsBackpressured_CompletesPromptlyAndCleanly()
    {
        // PipeOptions.Default pauses FlushAsync at 64 KiB (128 * 512 bytes). Script an extra
        // chunk so the pump stays paused on backpressure rather than parking on an idle read.
        const int chunkSize = 512;
        const int pauseChunks = 128;
        var chunks = Enumerable.Range(0, pauseChunks + 1)
            .Select(_ => new byte[chunkSize])
            .ToArray();
        var stream = new FakeSerialStream(chunks);
        var pipe = new SerialDuplexPipe(stream);

        await stream.ReadsStarted(pauseChunks).WaitAsync(TimeSpan.FromSeconds(5));

        await pipe.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        var read = await pipe.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(read.IsCompleted);
        Assert.Equal(pauseChunks * chunkSize, read.Buffer.Length);
    }

    [Fact]
    public async Task DisposeAsync_CompletesOutput()
    {
        var stream = new FakeSerialStream();
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        await pipe.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Throws<InvalidOperationException>(() => pipe.Output.GetMemory());
    }

    [Fact]
    public async Task DisposeAsync_WithUnflushedOutput_DiscardsStagedBytesAndCompletesOutput()
    {
        var stream = new FakeSerialStream();
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        pipe.Output.GetMemory(4);
        pipe.Output.Advance(4);

        await pipe.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, stream.WriteCount);
        Assert.Throws<InvalidOperationException>(() => pipe.Output.GetMemory());
    }

    [Fact]
    public async Task DisposeAsync_WhenOutputStreamIsClosed_StillCompletesDisposal()
    {
        var stream = new FakeSerialStream();
        var pipe = new SerialDuplexPipe(stream);
        await stream.Parked.WaitAsync(Token());

        pipe.Output.GetMemory(4);
        pipe.Output.Advance(4);
        stream.WriteException = new ObjectDisposedException("serialPort");

        await pipe.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, stream.WriteCount);
        Assert.Throws<InvalidOperationException>(() => pipe.Output.GetMemory());
    }
}
