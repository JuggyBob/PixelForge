namespace PixelForge.Domain.Concurrency;

/// <summary>
/// Process-wide singleton gate serializing native inference (ONNX Runtime
/// runs and NCNN subprocesses) across every engine, so GPU/CPU native work
/// submitted through different engines never overlaps. Promoted here from
/// the Upscaling assembly (IMG-16) so ImageTools segmentation and NCNN
/// runs take the same gate as the ONNX upscaler/RIFE paths.
/// </summary>
public static class SharedInferenceGate
{
    private static readonly SemaphoreSlim GateInternal = new(1, 1);

    /// <summary>The underlying one-permit semaphore (shared process-wide).</summary>
    public static SemaphoreSlim Gate => GateInternal;

    public static Task WaitAsync(CancellationToken cancellationToken = default) =>
        GateInternal.WaitAsync(cancellationToken);

    /// <summary>Releases one permit; safe against double/stale releases.</summary>
    public static void Release()
    {
        try
        {
            GateInternal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already at full count: a stale release must not corrupt the gate.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Acquires the gate (optionally bounded by <paramref name="timeout"/> in
    /// addition to <paramref name="cancellationToken"/>) and returns a lease
    /// whose disposal releases it exactly once. Timeout/cancellation surface
    /// as <see cref="OperationCanceledException"/>; callers distinguish the
    /// two by testing their own token.
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (timeout is { } limit)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(limit);
            await GateInternal.WaitAsync(timeoutCts.Token);
        }
        else
        {
            await GateInternal.WaitAsync(cancellationToken);
        }

        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Release();
        }
    }
}
