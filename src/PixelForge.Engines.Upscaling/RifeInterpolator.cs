using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Concurrency;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Engines.Upscaling;

/// <summary>
/// ONNX Runtime implementation of RIFE frame interpolation. It deliberately
/// shares the same DirectML/CPU runtime and session-reuse policy as the image
/// upscaler; no Python, CUDA or external runtime is required.
/// </summary>
public sealed class RifeInterpolator : IFrameInterpolator, IDisposable
{
    private readonly ConcurrentDictionary<SessionKey, SessionHolder> _sessions = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private bool _disposed;
    private readonly ILogger<RifeInterpolator> _logger;
    private readonly bool _cpuAvailable;
    private readonly bool _directMlAvailable;
    private readonly string? _runtimeError;
    private const double MidpointTimestepEpsilon = 1e-6;
    // IMG-11: per-frame pixel cap (~40 MP, matching the AI upscaler source
    // cap) evaluated in long arithmetic before any tensor allocation.
    internal const long MaxFramePixels = 40_000_000;
    // IMG-09: strict bound for validation smoke tests.
    private static readonly TimeSpan ModelValidationTimeout = TimeSpan.FromSeconds(60);
    private readonly Timer _idleCleanup;

    public RifeInterpolator(ILogger<RifeInterpolator> logger)
    {
        _logger = logger;
        try
        {
            var providers = OrtEnv.Instance().GetAvailableProviders();
            _cpuAvailable = providers.Contains("CPUExecutionProvider", StringComparer.OrdinalIgnoreCase);
            _directMlAvailable = providers.Contains("DmlExecutionProvider", StringComparer.OrdinalIgnoreCase);
            if (!_cpuAvailable && !_directMlAvailable)
                _runtimeError = "ONNX Runtime reported no execution providers.";
        }
        catch (Exception ex)
        {
            _runtimeError = ex.Message;
            _logger.LogError(ex, "RIFE could not initialize ONNX Runtime");
        }

        // IMG-11: idle eviction mirroring UpscalingEngine.CleanupIdleSessions
        // (IsIdleSince previously had no caller; sessions accumulated).
        _idleCleanup = new Timer(_ => CleanupIdleSessions(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
    }

    public async Task<FrameInterpolationResult> InterpolateFrameAsync(string modelPath, byte[] firstRgb24,
        byte[] secondRgb24, int width, int height, double timestep, ExecutionProviderKind provider,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("The RIFE model is not installed.", modelPath);
        if (width <= 0 || height <= 0)
            throw new ArgumentException("The frame dimensions must be positive.");
        // IMG-11: checked pixel arithmetic - int width*height*3 overflowed
        // (wrapping to a small positive) for huge frames before the length
        // check, bypassing any guard and allocating padded float tensors.
        var pixels = (long)width * height;
        if (pixels > MaxFramePixels)
            throw new InvalidOperationException(
                $"The frame is {pixels} megapixels, exceeding the {MaxFramePixels / 1_000_000} megapixel safety limit for interpolation. Resize the video frames or use a lower resolution first.");
        if (firstRgb24.Length != pixels * 3 || secondRgb24.Length != pixels * 3)
            throw new ArgumentException("The frame buffers do not match the supplied dimensions.");

        var multiple = 64;
        var paddedWidth = RoundUp(width, multiple);
        var paddedHeight = RoundUp(height, multiple);
        var attempts = provider == ExecutionProviderKind.Cpu
            ? new[] { ExecutionProviderKind.Cpu }
            : _directMlAvailable
                ? new[] { ExecutionProviderKind.DirectML, ExecutionProviderKind.Cpu }
                : new[] { ExecutionProviderKind.Cpu };

        var errors = new List<string>();
        string? warning = null;
        foreach (var attempt in attempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var holder = await GetSessionAsync(modelPath, attempt, cancellationToken);
            try
            {
                // Midpoint-only models (no timestep input, or a descriptor
                // flag fixing the timestep at the midpoint) always emit the
                // midpoint frame; honouring any other timestep would silently
                // duplicate the midpoint. Validation should prevent this, so
                // this is defence-in-depth and must not fall back or retry.
                if (holder.EffectiveMidpointOnly && Math.Abs(timestep - 0.5) > MidpointTimestepEpsilon)
                    throw new InvalidOperationException(
                        $"This interpolation model only produces a midpoint frame (timestep 0.5); " +
                        $"requested timestep {timestep} cannot be honoured. " +
                        "Use 2x frame-rate conversion for midpoint-only models.");
                await SharedInferenceGate.WaitAsync(cancellationToken);
                try
                {
                    var result = await Task.Run(() => Run(holder, firstRgb24, secondRgb24, width, height,
                        paddedWidth, paddedHeight, timestep), cancellationToken);
                    return new FrameInterpolationResult
                    {
                        Rgb24 = result,
                        Provider = attempt,
                        Warning = warning
                    };
                }
                finally
                {
                    SharedInferenceGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException) when (holder.EffectiveMidpointOnly &&
                        Math.Abs(timestep - 0.5) > MidpointTimestepEpsilon)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RIFE inference failed with {Provider}", attempt);
                errors.Add($"{ProviderName(attempt)}: {ex.Message}");
                RemoveSession(modelPath, attempt);
                if (attempt != ExecutionProviderKind.Cpu)
                    warning = $"{ProviderName(attempt)} failed; frame interpolation fell back to the CPU.";
            }
            finally
            {
                holder.EndUse();
            }
        }

        throw new InvalidOperationException("RIFE inference failed on every available execution provider. " +
                                            string.Join(" | ", errors));
    }

    public async Task<ModelValidationResult> ValidateModelAsync(string modelPath, ModelDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(modelPath))
            return ModelValidationResult.Fail("The model file does not exist.");
        if (!_cpuAvailable && !_directMlAvailable)
            return ModelValidationResult.Fail(_runtimeError ?? "ONNX Runtime is unavailable.");
        try
        {
            // IMG-09: validation smoke Runs take the shared inference gate
            // under a strict timeout, token checked before/after the Run
            // (a single native Run cannot be interrupted mid-flight;
            // subprocess isolation is a HANDOFF to the Cli/host slice).
            using var validationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            validationCts.CancelAfter(ModelValidationTimeout);
            using var gateLease = await SharedInferenceGate.AcquireAsync(validationCts.Token);
            validationCts.Token.ThrowIfCancellationRequested();
            using var session = CreateSession(modelPath, ExecutionProviderKind.Cpu, out var inputNames,
                out var inputDims, out var outputDims);
            validationCts.Token.ThrowIfCancellationRequested();
            var descriptorFlags = ResolveDescriptorFlags(modelPath, descriptor);
            var plan = Classify(inputNames, inputDims, descriptorFlags.ExpectsBgr, descriptorFlags.MidpointOnly);
            if (plan.Kind == InterpolationInputKind.Invalid)
                return ModelValidationResult.Fail(
                    "Interpolation model must expose a supported input layout: two 3-channel frame inputs with an optional timestep, or one 6-channel concatenated-frames input plus a timestep.",
                    $"Inputs: {string.Join(", ", inputNames)}");
            if (outputDims.Length != 4 || (outputDims[1] > 0 && outputDims[1] != 3))
                return ModelValidationResult.Fail("Interpolation model must produce a 3-channel image tensor.");

            const int size = 64;
            var smokeInputs = new List<NamedOnnxValue>();
            if (plan.IsConcat)
            {
                var concat = new float[6 * size * size];
                Array.Fill(concat, 0.5f);
                smokeInputs.Add(NamedOnnxValue.CreateFromTensor(inputNames[plan.ConcatIndex],
                    new DenseTensor<float>(concat, [1, 6, size, size])));
            }
            else
            {
                var frame = new float[3 * size * size];
                Array.Fill(frame, 0.5f);
                smokeInputs.Add(NamedOnnxValue.CreateFromTensor(inputNames[0],
                    new DenseTensor<float>(frame, [1, 3, size, size])));
                smokeInputs.Add(NamedOnnxValue.CreateFromTensor(inputNames[1],
                    new DenseTensor<float>(frame, [1, 3, size, size])));
            }
            if (plan.HasTimestep)
            {
                // Respect the declared timestep rank: scalar [1] for some
                // exports (e.g. IFRNet, EMA-VFI), 1x1x1x1 for RIFE 4.25.
                var timestep = plan.TimestepRank == 1
                    ? new DenseTensor<float>(new[] { 0.5f }, [1])
                    : new DenseTensor<float>(new[] { 0.5f }, [1, 1, 1, 1]);
                smokeInputs.Add(NamedOnnxValue.CreateFromTensor(inputNames[plan.TimestepIndex], timestep));
            }
            validationCts.Token.ThrowIfCancellationRequested();
            using var results = session.Run(smokeInputs, [session.OutputMetadata.First().Key]);
            validationCts.Token.ThrowIfCancellationRequested();
            var dims = results.First().AsTensor<float>().Dimensions.ToArray();
            if (dims.Length != 4 || dims[2] != size || dims[3] != size)
                return ModelValidationResult.Fail("Interpolation model produced an unexpected output size.",
                    $"Output: {string.Join(" × ", dims)}");

            return ModelValidationResult.Ok(1,
                string.Join(", ", inputNames.Select((n, i) => $"{n}:{FormatShape(inputDims[i])}")),
                FormatShape(dims));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelValidationResult.Fail(
                $"Model validation timed out after {ModelValidationTimeout.TotalSeconds:0} seconds (waiting for the inference gate or running the smoke test).");
        }
        catch (Exception ex)
        {
            return ModelValidationResult.Fail("The interpolation ONNX model could not be loaded: " + ex.Message,
                ex.ToString());
        }
    }

    private byte[] Run(SessionHolder holder, byte[] first, byte[] second, int width, int height,
        int paddedWidth, int paddedHeight, double timestep)
    {
        if (holder.Plan.Kind == InterpolationInputKind.Invalid)
            throw new InvalidOperationException("Unsupported interpolation model input layout.");
        if (holder.Plan.IsConcat)
            return RunConcat(holder, first, second, width, height, paddedWidth, paddedHeight, timestep);

        var plane = paddedWidth * paddedHeight;
        var input0 = new float[3 * plane];
        var input1 = new float[3 * plane];
        // IMG-18: honour ExpectsBgr for two-frame models too (the concat
        // path already swapped): RGB buffers in, BGR-ordered channels out.
        var expectsBgr = holder.Plan.ExpectsBgr;
        for (var y = 0; y < paddedHeight; y++)
        {
            var sourceY = Math.Min(y, height - 1);
            for (var x = 0; x < paddedWidth; x++)
            {
                var sourceX = Math.Min(x, width - 1);
                var source = (sourceY * width + sourceX) * 3;
                var destination = y * paddedWidth + x;
                if (expectsBgr)
                {
                    input0[destination] = first[source + 2] / 255f;
                    input0[plane + destination] = first[source + 1] / 255f;
                    input0[2 * plane + destination] = first[source] / 255f;
                    input1[destination] = second[source + 2] / 255f;
                    input1[plane + destination] = second[source + 1] / 255f;
                    input1[2 * plane + destination] = second[source] / 255f;
                }
                else
                {
                    input0[destination] = first[source] / 255f;
                    input0[plane + destination] = first[source + 1] / 255f;
                    input0[2 * plane + destination] = first[source + 2] / 255f;
                    input1[destination] = second[source] / 255f;
                    input1[plane + destination] = second[source + 1] / 255f;
                    input1[2 * plane + destination] = second[source + 2] / 255f;
                }
            }
        }

        var runInputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(holder.InputNames[0],
                new DenseTensor<float>(input0, [1, 3, paddedHeight, paddedWidth])),
            NamedOnnxValue.CreateFromTensor(holder.InputNames[1],
                new DenseTensor<float>(input1, [1, 3, paddedHeight, paddedWidth]))
        };
        if (holder.HasTimestep)
        {
            var timeTensor = holder.TimestepRank switch
            {
                1 => new DenseTensor<float>(new[] { (float)timestep }, [1]),
                _ => new DenseTensor<float>(new[] { (float)timestep }, [1, 1, 1, 1])
            };
            runInputs.Add(NamedOnnxValue.CreateFromTensor(holder.InputNames[2], timeTensor));
        }

        using var results = holder.Session.Run(runInputs, [holder.OutputName]);
        var output = results.First().AsTensor<float>();
        var dims = output.Dimensions.ToArray();
        if (dims.Length != 4 || dims[2] < height || dims[3] < width)
            throw new InvalidOperationException("RIFE returned an unexpected output tensor.");

        var outPlane = dims[2] * dims[3];
        var dense = output as DenseTensor<float>;
        var span = dense is not null ? dense.Buffer.Span : Span<float>.Empty;
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var source = y * dims[3] + x;
                var destination = (y * width + x) * 3;
                var channel0 = span.Length > 0 ? span[source] : output[0, 0, y, x];
                var channel1 = span.Length > 0 ? span[outPlane + source] : output[0, 1, y, x];
                var channel2 = span.Length > 0 ? span[2 * outPlane + source] : output[0, 2, y, x];
                if (expectsBgr)
                {
                    rgb[destination] = ToByte(channel2);
                    rgb[destination + 1] = ToByte(channel1);
                    rgb[destination + 2] = ToByte(channel0);
                }
                else
                {
                    rgb[destination] = ToByte(channel0);
                    rgb[destination + 1] = ToByte(channel1);
                    rgb[destination + 2] = ToByte(channel2);
                }
            }
        }

        return rgb;
    }

    // ConcatPlusTimestep layout (e.g. EMA-VFI-Small): one [1,6,Hpad,Wpad]
    // tensor holding frame0 in channels 0-2 and frame1 in channels 3-5,
    // plus a timestep tensor. When the descriptor expects BGR channels,
    // R/B are swapped on the way in and swapped back on the way out.
    private byte[] RunConcat(SessionHolder holder, byte[] first, byte[] second, int width, int height,
        int paddedWidth, int paddedHeight, double timestep)
    {
        var plane = paddedWidth * paddedHeight;
        var input = new float[6 * plane];
        var expectsBgr = holder.Plan.ExpectsBgr;
        for (var y = 0; y < paddedHeight; y++)
        {
            var sourceY = Math.Min(y, height - 1);
            for (var x = 0; x < paddedWidth; x++)
            {
                var sourceX = Math.Min(x, width - 1);
                var destination = y * paddedWidth + x;
                var firstSource = (sourceY * width + sourceX) * 3;
                var secondSource = firstSource;
                if (expectsBgr)
                {
                    input[destination] = first[firstSource + 2] / 255f;
                    input[plane + destination] = first[firstSource + 1] / 255f;
                    input[2 * plane + destination] = first[firstSource] / 255f;
                    input[3 * plane + destination] = second[secondSource + 2] / 255f;
                    input[4 * plane + destination] = second[secondSource + 1] / 255f;
                    input[5 * plane + destination] = second[secondSource] / 255f;
                }
                else
                {
                    input[destination] = first[firstSource] / 255f;
                    input[plane + destination] = first[firstSource + 1] / 255f;
                    input[2 * plane + destination] = first[firstSource + 2] / 255f;
                    input[3 * plane + destination] = second[secondSource] / 255f;
                    input[4 * plane + destination] = second[secondSource + 1] / 255f;
                    input[5 * plane + destination] = second[secondSource + 2] / 255f;
                }
            }
        }

        var timestepValue = holder.Plan.MidpointOnly ? 0.5f : (float)timestep;
        var timeTensor = holder.TimestepRank switch
        {
            1 => new DenseTensor<float>(new[] { timestepValue }, [1]),
            _ => new DenseTensor<float>(new[] { timestepValue }, [1, 1, 1, 1])
        };
        var runInputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(holder.InputNames[holder.Plan.ConcatIndex],
                new DenseTensor<float>(input, [1, 6, paddedHeight, paddedWidth])),
            NamedOnnxValue.CreateFromTensor(holder.InputNames[holder.Plan.TimestepIndex], timeTensor)
        };

        using var results = holder.Session.Run(runInputs, [holder.OutputName]);
        var output = results.First().AsTensor<float>();
        var dims = output.Dimensions.ToArray();
        if (dims.Length != 4 || dims[2] < height || dims[3] < width)
            throw new InvalidOperationException("Interpolation model returned an unexpected output tensor.");

        var outPlane = dims[2] * dims[3];
        var dense = output as DenseTensor<float>;
        var span = dense is not null ? dense.Buffer.Span : Span<float>.Empty;
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var source = y * dims[3] + x;
                var destination = (y * width + x) * 3;
                var channel0 = span.Length > 0 ? span[source] : output[0, 0, y, x];
                var channel1 = span.Length > 0 ? span[outPlane + source] : output[0, 1, y, x];
                var channel2 = span.Length > 0 ? span[2 * outPlane + source] : output[0, 2, y, x];
                if (expectsBgr)
                {
                    rgb[destination] = ToByte(channel2);
                    rgb[destination + 1] = ToByte(channel1);
                    rgb[destination + 2] = ToByte(channel0);
                }
                else
                {
                    rgb[destination] = ToByte(channel0);
                    rgb[destination + 1] = ToByte(channel1);
                    rgb[destination + 2] = ToByte(channel2);
                }
            }
        }

        return rgb;
    }

    // IMG-01: returns a holder with a use already acquired (TryBeginUse);
    // callers must pair with EndUse. Eviction/removal/disposal use
    // RequestDispose so a holder queued on the inference gate or mid-Run is
    // never disposed under its user (mirrors UpscalingEngine.SessionHolder).
    // The previous binary Interlocked.Exchange flag let the first finisher
    // mark the holder idle while a second caller was still using it.
    private async Task<SessionHolder> GetSessionAsync(string modelPath, ExecutionProviderKind provider,
        CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RifeInterpolator));
        var key = new SessionKey(modelPath, File.GetLastWriteTimeUtc(modelPath).Ticks, provider);
        if (_sessions.TryGetValue(key, out var existing) && existing.TryBeginUse())
            return existing;

        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RifeInterpolator));
            if (_sessions.TryGetValue(key, out existing))
            {
                if (existing.TryBeginUse()) return existing;
                _sessions.TryRemove(key, out _);
            }
            foreach (var old in _sessions.Keys.Where(k => k.Provider == provider &&
                         string.Equals(k.Path, modelPath, StringComparison.OrdinalIgnoreCase) && k != key).ToList())
            {
                if (_sessions.TryRemove(old, out var removed)) removed.RequestDispose();
            }

            var holder = await Task.Run(() =>
            {
                var session = CreateSession(modelPath, provider, out var inputNames, out var inputDims, out _);
                var descriptorFlags = ResolveDescriptorFlags(modelPath);
                var plan = Classify(inputNames, inputDims, descriptorFlags.ExpectsBgr, descriptorFlags.MidpointOnly);
                return new SessionHolder(key, session, inputNames, session.OutputMetadata.First().Key, plan);
            }, cancellationToken);
            if (_disposed)
            {
                holder.RequestDispose();
                throw new ObjectDisposedException(nameof(RifeInterpolator));
            }
            _sessions[key] = holder;
            holder.TryBeginUse();
            return holder;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private InferenceSession CreateSession(string modelPath, ExecutionProviderKind provider,
        out IReadOnlyList<string> inputNames, out IReadOnlyList<int[]> inputDims, out int[] outputDims)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        try
        {
            if (provider == ExecutionProviderKind.DirectML)
            {
                options.AppendExecutionProvider_DML(0);
                options.EnableMemoryPattern = false;
            }
            else
            {
                options.AppendExecutionProvider_CPU(0);
                options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
                options.InterOpNumThreads = 1;
            }

            var session = new InferenceSession(modelPath, options);
            var inputs = session.InputMetadata
                .Select(i => (Name: i.Key, Dims: i.Value.Dimensions.ToArray()))
                .ToList();
            // BUG-12: downstream code uses [frame0, frame1, timestep];
            // canonicalise here so enumeration order cannot swap roles.
            var ordered = OrderRifeInputs(inputs);
            inputNames = ordered.Select(i => i.Name).ToList();
            inputDims = ordered.Select(i => i.Dims).ToList();
            outputDims = session.OutputMetadata.First().Value.Dimensions.ToArray();
            return session;
        }
        finally
        {
            options.Dispose();
        }
    }

    // IMG-11: mirrors UpscalingEngine.CleanupIdleSessions.
    private void CleanupIdleSessions()
    {
        if (_disposed) return;
        var cutoff = Environment.TickCount64 - (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        foreach (var (key, holder) in _sessions)
        {
            if (holder.IsIdleSince(cutoff) && _sessions.TryRemove(key, out var removed))
            {
                removed.RequestDispose();
                _logger.LogDebug("Released idle RIFE session {Model} {Provider}", key.Path, key.Provider);
            }
        }
    }

    private void RemoveSession(string modelPath, ExecutionProviderKind provider)
    {
        foreach (var key in _sessions.Keys.Where(k => k.Provider == provider &&
                     string.Equals(k.Path, modelPath, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            // IMG-01: deferred; a queued second caller may still hold a use.
            if (_sessions.TryRemove(key, out var holder)) holder.RequestDispose();
        }
    }

    // BUG-12: identify the timestep input from its metadata (a key naming
    // it and/or a scalar or 1x1x1x1 shape), and order the two frames by
    // strict numbered keys (input1/input.2/frame_0) when both carry
    // distinct numbers. Ambiguous metadata keeps the legacy order.
    private static List<(string Name, int[] Dims)> OrderRifeInputs(List<(string Name, int[] Dims)> inputs)
    {
        if (inputs.Count == 2)
        {
            // Concat exports (e.g. EMA-VFI) expose one 6-channel frames
            // tensor plus a timestep: the 6-channel input comes first by
            // classification, regardless of its name or position.
            var concatIndex = inputs.FindIndex(i => i.Dims.Length == 4 && i.Dims[1] == 6);
            if (concatIndex >= 0 && IsTimestepShape(inputs[1 - concatIndex].Dims))
            {
                return concatIndex == 0
                    ? inputs
                    : new List<(string Name, int[] Dims)> { inputs[concatIndex], inputs[1 - concatIndex] };
            }

            // Midpoint-only exports expose img0/img1 only; order them by
            // their numbered suffix when enumeration reversed them.
            if (TryGetFrameIndex(inputs[0].Name, out var firstFrame) &&
                TryGetFrameIndex(inputs[1].Name, out var secondFrame) &&
                secondFrame < firstFrame)
                return new List<(string Name, int[] Dims)> { inputs[1], inputs[0] };
            return inputs;
        }

        if (inputs.Count != 3) return inputs;

        var candidates = new List<int>();
        for (var i = 0; i < inputs.Count; i++)
        {
            if (IsTimestepShape(inputs[i].Dims)) candidates.Add(i);
        }

        var timestepIndex = 2;
        var named = candidates.Where(i => inputs[i].Name.Contains("time", StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 1) timestepIndex = named[0];
        else if (candidates.Count == 1) timestepIndex = candidates[0];

        var frames = new List<(string Name, int[] Dims)>();
        for (var i = 0; i < inputs.Count; i++)
        {
            if (i != timestepIndex) frames.Add(inputs[i]);
        }

        if (frames.Count == 2 &&
            TryGetFrameIndex(frames[0].Name, out var firstIndex) &&
            TryGetFrameIndex(frames[1].Name, out var secondIndex) &&
            secondIndex < firstIndex)
        {
            (frames[0], frames[1]) = (frames[1], frames[0]);
        }

        var ordered = new List<(string Name, int[] Dims)>(frames) { inputs[timestepIndex] };
        return ordered;
    }

    internal enum InterpolationInputKind
    {
        Invalid,
        FramesPlusTimestep,
        FramesOnly,
        ConcatPlusTimestep
    }

    internal sealed record InterpolationInputPlan(
        InterpolationInputKind Kind,
        bool HasTimestep,
        bool IsConcat,
        bool ExpectsBgr,
        bool MidpointOnly,
        int TimestepIndex = -1,
        int ConcatIndex = -1,
        int TimestepRank = 0)
    {
        public bool IsValid => Kind != InterpolationInputKind.Invalid;

        // A no-timestep (FramesOnly) model always emits the midpoint, as
        // does any model whose descriptor flags it midpoint-only (even
        // when it still carries a fixed timestep input, e.g. EMA-VFI).
        public bool EffectiveMidpointOnly =>
            MidpointOnly || Kind == InterpolationInputKind.FramesOnly;
    }

    // Pure metadata classification of a session input list into one of
    // the supported interpolation layouts. Timestep inputs are recognised
    // by shape (rank 1, or 1x1x1x1 up to dynamic dims); a 6-channel
    // frames tensor is recognised by channel count alone, so the
    // timestep in a concat layout is simply the non-6-channel input,
    // wherever it appears.
    internal static InterpolationInputPlan Classify(
        IReadOnlyList<string> names, IReadOnlyList<int[]> dims, bool expectsBgr, bool midpointOnly)
    {
        InterpolationInputPlan Invalid() =>
            new(InterpolationInputKind.Invalid, false, false, expectsBgr, midpointOnly);

        if (names is null || dims is null || names.Count != dims.Count) return Invalid();

        static bool IsFrame(int[] d) => d.Length == 4 && (d[1] == 3 || d[1] <= 0);
        static bool IsConcat6(int[] d) => d.Length == 4 && d[1] == 6;

        if (dims.Count == 3)
        {
            var timestepIndex = -1;
            var frames = 0;
            for (var i = 0; i < dims.Count; i++)
            {
                if (IsTimestepShape(dims[i]) && !IsFrame(dims[i]))
                {
                    if (timestepIndex >= 0) return Invalid();
                    timestepIndex = i;
                }
                else if (IsFrame(dims[i]))
                {
                    frames++;
                }
                else
                {
                    return Invalid();
                }
            }

            return timestepIndex >= 0 && frames == 2
                ? new InterpolationInputPlan(InterpolationInputKind.FramesPlusTimestep, true, false,
                    expectsBgr, midpointOnly, timestepIndex, -1, dims[timestepIndex].Length)
                : Invalid();
        }

        if (dims.Count == 2)
        {
            if (IsFrame(dims[0]) && IsFrame(dims[1]))
                return new InterpolationInputPlan(InterpolationInputKind.FramesOnly, false, false,
                    expectsBgr, midpointOnly);

            var concatIndex = IsConcat6(dims[0]) ? 0 : IsConcat6(dims[1]) ? 1 : -1;
            if (concatIndex >= 0)
            {
                var timestepIndex = 1 - concatIndex;
                if (IsTimestepShape(dims[timestepIndex]))
                    return new InterpolationInputPlan(InterpolationInputKind.ConcatPlusTimestep, true, true,
                        expectsBgr, midpointOnly, timestepIndex, concatIndex, dims[timestepIndex].Length);
            }

            return Invalid();
        }

        return Invalid();
    }

    // Descriptor flags come from the catalog entry matching the model
    // file name; an optional caller-supplied descriptor is only a
    // fallback for files that are not in the catalog.
    private static (bool ExpectsBgr, bool MidpointOnly) ResolveDescriptorFlags(string modelPath,
        ModelDescriptor? fallback = null)
    {
        var fileName = Path.GetFileName(modelPath);
        var descriptor = ModelCatalog.All.FirstOrDefault(m =>
                string.Equals(Path.GetFileName(m.FileName), fileName, StringComparison.OrdinalIgnoreCase))
            ?? fallback;
        return (descriptor?.InterpolationExpectsBgrChannels ?? false,
            descriptor?.InterpolationMidpointOnly ?? false);
    }

    private static bool IsTimestepShape(int[] dims) =>
        dims.Length == 1 ||
        (dims.Length == 4 && dims[1] <= 1 && dims[2] <= 1 && dims[3] <= 1);

    private static bool TryGetFrameIndex(string name, out int index)
    {
        index = -1;
        var trimmed = name.Trim();
        foreach (var prefix in new[] { "input", "frame", "img", "image" })
        {
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = trimmed[prefix.Length..].TrimStart('.', '_', '-');
            if (suffix.Length == 0 || !suffix.All(char.IsDigit)) continue;
            return int.TryParse(suffix, out index);
        }

        return false;
    }

    private static int RoundUp(int value, int multiple) =>
        Math.Max(multiple, (value + multiple - 1) / multiple * multiple);

    private static byte ToByte(float value) => (byte)Math.Clamp(value * 255f + 0.5f, 0f, 255f);
    private static string ProviderName(ExecutionProviderKind provider) =>
        provider == ExecutionProviderKind.DirectML ? "DirectML (GPU)" : "CPU";
    private static string FormatShape(IEnumerable<int> dims) =>
        string.Join(" × ", dims.Select(d => d <= 0 ? "?" : d.ToString()));

    public void Dispose()
    {
        _disposed = true;
        _idleCleanup.Dispose();
        // IMG-01: request-only disposal; in-flight/queued uses finish first.
        foreach (var holder in _sessions.Values) holder.RequestDispose();
        _sessions.Clear();
        _sessionGate.Dispose();
        // SharedInferenceGate is process-wide; disposing it here would
        // break UpscalingEngine and any later interpolator, so we never do.
    }

    private readonly record struct SessionKey(string Path, long Ticks, ExecutionProviderKind Provider);

    private sealed class SessionHolder : IDisposable
    {
        private readonly object _sync = new();
        private long _lastUsed = Environment.TickCount64;
        private int _useCount;
        private bool _disposeRequested;
        private bool _disposed;

        public SessionHolder(SessionKey key, InferenceSession session, IReadOnlyList<string> inputNames,
            string outputName, InterpolationInputPlan plan)
        {
            Key = key;
            Session = session;
            InputNames = inputNames;
            OutputName = outputName;
            Plan = plan;
            InputCount = inputNames.Count;
        }

        public SessionKey Key { get; }
        public InferenceSession Session { get; }
        public IReadOnlyList<string> InputNames { get; }
        public string OutputName { get; }
        public InterpolationInputPlan Plan { get; }
        public int InputCount { get; }
        public bool HasTimestep => Plan.HasTimestep;
        public bool IsConcat => Plan.IsConcat;
        public bool ExpectsBgr => Plan.ExpectsBgr;
        public bool MidpointOnly => Plan.MidpointOnly;
        public bool EffectiveMidpointOnly => Plan.EffectiveMidpointOnly;
        public int TimestepRank => Plan.TimestepRank;

        // IMG-01: refcounted acquire (was a binary Interlocked.Exchange flag
        // two concurrent callers could clear under each other).
        public bool TryBeginUse()
        {
            lock (_sync)
            {
                if (_disposed || _disposeRequested) return false;
                _useCount++;
                _lastUsed = Environment.TickCount64;
                return true;
            }
        }

        public void EndUse()
        {
            bool dispose;
            lock (_sync)
            {
                if (_useCount > 0) _useCount--;
                _lastUsed = Environment.TickCount64;
                dispose = _useCount == 0 && _disposeRequested && !_disposed;
                if (dispose) _disposed = true;
            }
            if (dispose) Session.Dispose();
        }

        public bool IsIdleSince(long cutoff)
        {
            lock (_sync)
            {
                return _useCount == 0 && !_disposeRequested && _lastUsed < cutoff;
            }
        }

        public void RequestDispose()
        {
            bool dispose;
            lock (_sync)
            {
                _disposeRequested = true;
                dispose = _useCount == 0 && !_disposed;
                if (dispose) _disposed = true;
            }
            if (dispose) Session.Dispose();
        }

        public void Dispose() => RequestDispose();
    }
}
