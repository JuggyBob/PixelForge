using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PixelForge.Composition;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PixelForge.Tests.Unit")]

namespace PixelForge.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintRootHelp();
            return 0;
        }

        if (args[0] == "help")
        {
            PrintCommandHelp(args.Skip(1).ToList());
            return 0;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            Console.WriteLine(GetVersion());
            return 0;
        }

        // IMG-09: validation-host verb must bypass DI/command parsing so a
        // broken model or broken composition can never take the host down
        // before it can report a verdict.
        if (args.Length > 0 && args[0] == "validate-model")
        {
            return await RunValidateModelAsync(args.Skip(1).ToArray());
        }

        var parsed = CommandLine.Parse(args);
        if (parsed.Errors.Count > 0)
        {
            foreach (var error in parsed.Errors)
                Console.Error.WriteLine(error);
            PrintRootHelp(parsed.Flags.Contains("json"));
            return 2;
        }

        if (parsed.Positionals.Count > 0 &&
            string.Equals(parsed.Positionals[0], "help", StringComparison.OrdinalIgnoreCase))
        {
            PrintCommandHelp(parsed.Positionals.Skip(1).ToList());
            return 0;
        }

        if (parsed.Flags.Contains("version"))
        {
            Console.WriteLine(GetVersion());
            return 0;
        }

        if (parsed.Flags.Contains("help"))
        {
            PrintCommandHelp(parsed.Positionals);
            return 0;
        }

        try
        {
            return await RunAsync(parsed);
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            PrintRootHelp(parsed.Flags.Contains("json"));
            return 2;
        }
        catch (JobValidationException ex)
        {
            Console.Error.WriteLine("Validation failed:");
            foreach (var issue in ex.Validation.Issues)
                Console.Error.WriteLine($"  - {issue.Code}: {issue.Details}");
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            if (parsed.Flags.Contains("verbose")) Console.Error.WriteLine(ex);
            return 1;
        }
    }

    // IMG-09: subprocess ONNX validation host. The desktop app spawns this
    // verb so a native crash while vetting an untrusted model file is
    // contained in this process instead of taking down the app.
    // Args: validate-model <modelPath> <upscale|interpolation> <fixedW> <fixedH> <scale> <minInput>
    // Last stdout line: PFVALIDATE:{"ok":bool,"error":"...","detail":"...","input":"...","output":"..."}
    private static Task<int> RunValidateModelAsync(string[] a)
    {
        static string Fmt(int[] d) => string.Join("x", d.Select(x => x > 0 ? x.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?"));
        static int Emit(bool ok, string error, string detail, string input, string output)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new { ok, error, detail, input, output });
            Console.WriteLine("PFVALIDATE:" + payload);
            return ok ? 0 : 1;
        }

        try
        {
            if (a.Length < 6)
                return Task.FromResult(Emit(false, "validate-model requires <modelPath> <kind> <fixedW> <fixedH> <scale> <minInput>.", "", "", ""));
            var modelPath = a[0];
            var kind = a[1];
            var fixedW = int.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
            var fixedH = int.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture);
            var scale = int.Parse(a[4], System.Globalization.CultureInfo.InvariantCulture);
            var minInput = int.Parse(a[5], System.Globalization.CultureInfo.InvariantCulture);
            if (!File.Exists(modelPath))
                return Task.FromResult(Emit(false, "The model file does not exist.", "", "", ""));

            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };
            options.AppendExecutionProvider_CPU(0);
            options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
            options.InterOpNumThreads = 1;
            using var session = new InferenceSession(modelPath, options);
            var inputs = session.InputMetadata
                .Select(i => (Name: i.Key, Dims: i.Value.Dimensions.ToArray()))
                .ToList();
            var outputMeta = session.OutputMetadata.First();
            var outputDims = outputMeta.Value.Dimensions.ToArray();

            if (string.Equals(kind, "interpolation", StringComparison.OrdinalIgnoreCase))
            {
                var concatIdx = -1;
                var frameIdx = new List<int>();
                var tsIdx = -1;
                for (var idx = 0; idx < inputs.Count; idx++)
                {
                    var d = inputs[idx].Dims;
                    if (d.Length == 4 && d[1] == 6 && concatIdx < 0) concatIdx = idx;
                    else if (d.Length == 4 && (d[1] == 3 || d[1] <= 0)) frameIdx.Add(idx);
                    else if (tsIdx < 0) tsIdx = idx;
                }
                if (concatIdx < 0 && frameIdx.Count < 2)
                    return Task.FromResult(Emit(false,
                        "Interpolation model must expose a supported input layout: two 3-channel frame inputs with an optional timestep, or one 6-channel concatenated-frames input plus a timestep.",
                        "Inputs: " + string.Join(", ", inputs.Select(i => i.Name)), "", Fmt(outputDims)));
                if (outputDims.Length != 4 || (outputDims[1] > 0 && outputDims[1] != 3))
                    return Task.FromResult(Emit(false, "Interpolation model must produce a 3-channel image tensor.", "", "", Fmt(outputDims)));

                const int size = 64;
                var runInputs = new List<NamedOnnxValue>();
                try
                {
                    if (concatIdx >= 0)
                    {
                        var data = new float[6 * size * size];
                        Array.Fill(data, 0.5f);
                        runInputs.Add(NamedOnnxValue.CreateFromTensor(inputs[concatIdx].Name,
                            new DenseTensor<float>(data, new[] { 1, 6, size, size })));
                    }
                    else
                    {
                        var data2 = new float[3 * size * size];
                        Array.Fill(data2, 0.5f);
                        foreach (var fi in frameIdx.Take(2))
                            runInputs.Add(NamedOnnxValue.CreateFromTensor(inputs[fi].Name,
                                new DenseTensor<float>(data2, new[] { 1, 3, size, size })));
                    }
                    if (tsIdx >= 0)
                    {
                        var td = inputs[tsIdx].Dims;
                        var tensor = td.Length == 1
                            ? new DenseTensor<float>(new[] { 0.5f }, new[] { 1 })
                            : new DenseTensor<float>(new[] { 0.5f }, new[] { 1, 1, 1, 1 });
                        runInputs.Add(NamedOnnxValue.CreateFromTensor(inputs[tsIdx].Name, tensor));
                    }
                    using var results = session.Run(runInputs, new[] { outputMeta.Key });
                    var od = results.First().AsTensor<float>().Dimensions.ToArray();
                    if (od.Length != 4 || (od[1] > 0 && od[1] != 3))
                        return Task.FromResult(Emit(false, "Interpolation model must produce a 3-channel image tensor.", "", "", Fmt(od)));
                    return Task.FromResult(Emit(true, "", "", Fmt(inputs[0].Dims), Fmt(od)));
                }
                finally
                {
                    // NamedOnnxValue is not disposable in ORT 1.24; values are
                    // released with the session/results disposal.
                }
            }

            var input = inputs[0];
            var inputDims = input.Dims;
            var fixedInput = fixedW > 0 && fixedH > 0;
            var isDynamic = inputDims.Any(x => x <= 0);
            if (!isDynamic && !fixedInput)
                return Task.FromResult(Emit(false, "The model requires a fixed input size and no fixed-tile profile is defined.", Fmt(inputDims), Fmt(inputDims), Fmt(outputDims)));
            if (fixedInput && inputDims.Length == 4 && inputDims[2] > 0 && inputDims[3] > 0 &&
                (inputDims[2] != fixedW || inputDims[3] != fixedH))
                return Task.FromResult(Emit(false, $"The model expects {fixedW}x{fixedH}, but the graph reports {Fmt(inputDims)}.", Fmt(inputDims), Fmt(inputDims), Fmt(outputDims)));
            if (inputDims.Length != 4 || (inputDims[1] > 0 && inputDims[1] != 3))
                return Task.FromResult(Emit(false, "The model does not accept a 4-D NCHW RGB input.", Fmt(inputDims), Fmt(inputDims), Fmt(outputDims)));
            if (outputDims.Length != 4 || (outputDims[1] > 0 && outputDims[1] != 3))
                return Task.FromResult(Emit(false, "The model does not produce a 3-channel image output.", Fmt(inputDims), Fmt(inputDims), Fmt(outputDims)));

            var testSize = fixedInput ? fixedW : Math.Max(16, minInput);
            if (testSize % 2 != 0) testSize++;
            var data3 = new float[3 * testSize * testSize];
            Array.Fill(data3, 0.5f);
            using var res = session.Run(
                new[] { NamedOnnxValue.CreateFromTensor(input.Name, new DenseTensor<float>(data3, new[] { 1, 3, testSize, testSize })) },
                new[] { outputMeta.Key });
            var od2 = res.First().AsTensor<float>().Dimensions.ToArray();
            if (od2.Length == 4 && od2[2] > 0 && od2[2] % testSize == 0 && od2[2] / testSize != scale)
                return Task.FromResult(Emit(false, $"The model upscales by {od2[2] / testSize}x, but the catalogue expects {scale}x.", $"Input {Fmt(inputDims)} -> output {Fmt(od2)}", Fmt(inputDims), Fmt(od2)));
            if (od2.Length != 4 || od2[2] != testSize * scale || od2[3] != testSize * scale)
                return Task.FromResult(Emit(false, "The model produced an unexpected output tensor.", $"Input {Fmt(inputDims)} -> output {Fmt(od2)}", Fmt(inputDims), Fmt(od2)));
            return Task.FromResult(Emit(true, "", "", $"Input {Fmt(inputDims)}", $"Output {Fmt(od2)}"));
        }
        catch (Exception ex)
        {
            var detail = ex.ToString();
            return Task.FromResult(Emit(false, "The ONNX model could not be loaded: " + ex.Message,
                detail.Length > 2000 ? detail[..2000] : detail, "", ""));
        }
    }

    private static async Task<int> RunAsync(CommandLine cli)
    {
        if (cli.Positionals.Count > 0 &&
            string.Equals(cli.Positionals[0], "ocr", StringComparison.OrdinalIgnoreCase) &&
            cli.Flags.Contains("review"))
        {
            Console.Error.WriteLine("--review requires the desktop review dialog. Run OCR in PixelForge without --review, or review the DOCX afterward.");
            return 2;
        }

        if (cli.Positionals.Count == 0)
        {
            PrintRootHelp(cli.Flags.Contains("json"));
            return 2;
        }

        var command = cli.Positionals[0].ToLowerInvariant();
        if (command is not ("convert" or "upscale" or "ocr" or "tools"))
        {
            Console.Error.WriteLine($"Unknown command: {command}");
            PrintRootHelp(cli.Flags.Contains("json"));
            return 2;
        }

        string subcommand;
        if (command == "ocr" && cli.Positionals.Count == 1)
        {
            subcommand = "ocr";
        }
        else if (cli.Positionals.Count >= 2)
        {
            subcommand = cli.Positionals[1].ToLowerInvariant();
        }
        else
        {
            PrintRootHelp(cli.Flags.Contains("json"));
            return 2;
        }

        if (command == "upscale" && subcommand is not ("image" or "video"))
        {
            Console.Error.WriteLine($"Unknown upscale command: {subcommand}");
            return 2;
        }
        if (command == "tools" && subcommand is not ("audio" or "image" or "video"))
        {
            Console.Error.WriteLine($"Unknown tools category: {subcommand}");
            return 2;
        }
        if (command == "convert")
        {
            try { _ = ParseCategory(subcommand); }
            catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        }

        var dataDir = cli.Get("data-dir");
        if (!string.IsNullOrWhiteSpace(dataDir))
            Environment.SetEnvironmentVariable("PIXELFORGE_DATA_DIR", Path.GetFullPath(dataDir));

        var services = new ServiceCollection().AddPixelForge().BuildServiceProvider();
        await using (services)
        {
            // X-13: Ctrl+C handler registered BEFORE initialization and
            // input scan (previously only after enqueue, so a Ctrl+C
            // during startup/scan was unhandled). First press cancels
            // cooperatively; a second press forces immediate exit.
            using var cts = new CancellationTokenSource();
            var cancelPressCount = 0;
            ConsoleCancelEventHandler cancel = (_, e) =>
            {
                if (Interlocked.Increment(ref cancelPressCount) >= 2)
                {
                    e.Cancel = false;
                    Console.Error.WriteLine("Cancelled (forced exit).");
                    Environment.Exit(130);
                }

                e.Cancel = true;
                cts.Cancel();
            };
            Console.CancelKeyPress += cancel;

            IWatchFolderService? watch = null;
            IJobService? jobs = null;
            try
            {
                await ServiceRegistration.InitializeAsync(services);
                watch = services.GetRequiredService<IWatchFolderService>();
                jobs = services.GetRequiredService<IJobService>();
                await jobs.StartAsync();
                var scanner = services.GetRequiredService<IFolderScanner>();
                var inspector = services.GetRequiredService<IMediaInspector>();
                var settingsService = services.GetRequiredService<ISettingsService>();
                var appPaths = services.GetRequiredService<IAppPaths>();

                var outputDirectory = cli.Get("output-dir") ?? cli.Get("output") ??
                                      (string.IsNullOrWhiteSpace(settingsService.Settings.General.DefaultOutputDirectory)
                                          ? appPaths.DefaultOutputDirectory
                                          : settingsService.Settings.General.DefaultOutputDirectory);
                outputDirectory = Path.GetFullPath(outputDirectory);
                Directory.CreateDirectory(outputDirectory);

                var inputs = await CollectInputsAsync(cli, scanner, inspector, subcommand, cts.Token);
                if (inputs.Count == 0)
                {
                    Console.Error.WriteLine("No input files matched the supplied paths.");
                    return 2;
                }

                var request = BuildRequest(command, subcommand, cli, settingsService.Settings, outputDirectory, inputs);
                var validation = await jobs.ValidateAsync(request);
                if (!validation.IsValid)
                {
                    Console.Error.WriteLine("Validation failed:");
                    foreach (var issue in validation.Issues)
                        Console.Error.WriteLine($"  - {issue.Code}: {issue.Details}");
                    return 2;
                }

                var job = await jobs.EnqueueAsync(request, cts.Token);
                var completion = new TaskCompletionSource<ProcessingJob>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChanged(object? sender, JobChangedEventArgs e)
                {
                    if (e.Job.Id != job.Id) return;
                    if (!cli.Flags.Contains("json"))
                        Console.Error.WriteLine($"{e.Job.StateText} · {e.Job.ProgressText}");
                    if (e.Job.IsTerminal) completion.TrySetResult(e.Job);
                }

                jobs.JobChanged += OnChanged;
                try
                {
                    if (job.IsTerminal) completion.TrySetResult(job);
                    if (cts.IsCancellationRequested) await jobs.CancelAsync(job.Id);
                    var completed = await WaitForJobCompletionAsync(completion.Task, cts.Token,
                        () => jobs.CancelAsync(job.Id));
                    return WriteResult(completed, cli.Flags.Contains("json"));
                }
                finally
                {
                    jobs.JobChanged -= OnChanged;
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
                // Stop watch before jobs (mirrors the WinUI shutdown order) so persisted
                // rules are saved and cannot enqueue side jobs during wind-down.
                try { if (watch is not null) await watch.StopAsync(); } catch { }
                try { if (jobs is not null) await jobs.StopAsync(); } catch { }
            }
        }
    }

    // X-13: bounded completion wait with escalation. Normal runs wait
    // indefinitely for the terminal event; once cancellation is
    // requested the job is asked to cancel and given a grace period -
    // a job that ignores cancellation surfaces as OperationCanceled
    // (exit 130) instead of hanging the CLI forever.
    private static async Task<ProcessingJob> WaitForJobCompletionAsync(Task<ProcessingJob> completion,
        CancellationToken cancellationToken, Func<Task> cancelJobAsync)
    {
        if (completion.IsCompleted) return await completion;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(completion, cancelled.Task) == completion)
            return await completion;

        try { await cancelJobAsync(); } catch { }
        var grace = Task.Delay(TimeSpan.FromSeconds(30));
        if (await Task.WhenAny(completion, grace) == completion)
            return await completion;
        throw new OperationCanceledException(
            "The job did not stop within 30 seconds of cancellation.", cancellationToken);
    }

    private static async Task<List<JobInput>> CollectInputsAsync(CommandLine cli, IFolderScanner scanner,
        IMediaInspector inspector, string categoryText, CancellationToken cancellationToken)
    {
        var inputs = new List<JobInput>();
        foreach (var path in cli.GetAll("input"))
        {
            if (Directory.Exists(path))
            {
                var category = ParseCategory(categoryText);
                if (category == MediaCategory.Archive && IsArchiveCreate(cli))
                {
                    var fullPath = Path.GetFullPath(path);
                    inputs.Add(new JobInput
                    {
                        Path = fullPath,
                        Info = new MediaInfo
                        {
                            FilePath = fullPath,
                            FileName = new DirectoryInfo(fullPath).Name,
                            Extension = "",
                            Category = MediaCategory.Archive,
                            FormatId = "folder",
                            FormatName = "Folder",
                            EngineId = "archives"
                        }
                    });
                    continue;
                }

                var scan = await scanner.ScanAsync(new FolderScanRequest
                {
                    FolderPath = Path.GetFullPath(path),
                    Recursive = cli.Flags.Contains("recursive"),
                    PreserveFolderStructure = true,
                    TargetCategory = category
                }, null, cancellationToken);
                foreach (var file in scan.IncludedFiles)
                    inputs.Add(new JobInput
                    {
                        Path = file.Path,
                        Info = file.Info,
                        RelativeDirectory = file.RelativeDirectory
                    });
            }
            else if (File.Exists(path))
            {
                MediaInfo? info = null;
                try { info = await inspector.InspectAsync(Path.GetFullPath(path), null, cancellationToken); }
                catch (Exception ex)
                {
                    // X-20: name the uninspectable input instead of
                    // proceeding silently to an opaque validation failure.
                    Console.Error.WriteLine($"Warning: could not inspect '{path}': {ex.Message}");
                }
                inputs.Add(new JobInput { Path = Path.GetFullPath(path), Info = info });
            }
            else
            {
                throw new CliUsageException($"Input not found: {path}");
            }
        }

        foreach (var directory in cli.GetAll("input-dir"))
        {
            var category = ParseCategory(categoryText);
            var scan = await scanner.ScanAsync(new FolderScanRequest
            {
                FolderPath = Path.GetFullPath(directory),
                Recursive = cli.Flags.Contains("recursive"),
                PreserveFolderStructure = true,
                TargetCategory = category
            }, null, cancellationToken);
            foreach (var file in scan.IncludedFiles)
                inputs.Add(new JobInput
                {
                    Path = file.Path,
                    Info = file.Info,
                    RelativeDirectory = file.RelativeDirectory
                });
        }

        return inputs
            .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static bool IsArchiveCreate(CommandLine cli) =>
        !string.Equals(cli.Get("action"), "repackage", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(cli.Get("action"), "extract", StringComparison.OrdinalIgnoreCase);

    private static JobRequest BuildRequest(string command, string subcommand, CommandLine cli,
        AppSettings defaults, string outputDirectory, IReadOnlyList<JobInput> inputs)
    {
        var collision = ParseCollision(cli.Get("collision"), "collision");
        if (cli.Flags.Contains("overwrite")) collision = CollisionPolicy.Overwrite;
        var suffix = cli.Get("suffix") ?? "";

        if (command == "convert")
        {
            var category = ParseCategory(subcommand);
            OperationSettings settings = category switch
            {
                MediaCategory.Image => BuildImageSettings(cli, defaults, outputDirectory, collision, suffix),
                MediaCategory.Audio => BuildAudioSettings(cli, defaults, outputDirectory, collision, suffix),
                MediaCategory.Video => BuildVideoSettings(cli, defaults, outputDirectory, collision, suffix),
                MediaCategory.Document => new DocumentConversionSettings
                {
                    OutputFormatId = cli.Get("format") ?? "pdf",
                    OutputDirectory = outputDirectory,
                    CollisionPolicy = collision,
                    FileNameSuffix = suffix,
                    PreserveMetadata = !cli.Flags.Contains("strip-metadata")
                },
                MediaCategory.Ebook => new EbookConversionSettings
                {
                    OutputFormatId = cli.Get("format") ?? "epub",
                    OutputDirectory = outputDirectory,
                    CollisionPolicy = collision,
                    FileNameSuffix = suffix,
                    PreserveMetadata = !cli.Flags.Contains("strip-metadata")
                },
                MediaCategory.Archive => new ArchiveConversionSettings
                {
                    OutputFormatId = cli.Get("format") ?? "zip",
                    Action = ParseEnum(cli.Get("action"), ArchiveAction.Create, "action"),
                    CompressionLevel = ParseInt(cli.Get("compression"), 5, "compression"),
                    OutputDirectory = outputDirectory,
                    CollisionPolicy = collision,
                    FileNameSuffix = suffix
                },
                _ => throw new ArgumentException($"Unsupported category: {subcommand}")
            };
            return new JobRequest
            {
                Operation = settings.Operation,
                Title = cli.Get("title") ?? $"CLI {subcommand} conversion",
                Settings = settings,
                Inputs = inputs
            };
        }

        if (command == "upscale" && subcommand == "image")
        {
            var method = ParseEnum(cli.Get("method"), UpscaleMethod.Ai, "method");
            var settings = new UpscaleSettings
            {
                Method = method,
                Algorithm = ParseEnum(cli.Get("algorithm"), ResamplingAlgorithm.Lanczos, "algorithm"),
                ModelId = cli.Get("model") ?? defaults.Upscaler.ModelId,
                ScaleFactor = ParseInt(cli.Get("scale"), defaults.Upscaler.ScaleFactor, "scale"),
                ExecutionProvider = ParseEnum(cli.Get("provider"), ExecutionProviderKind.Auto, "provider"),
                TileSize = ParseInt(cli.Get("tile"), defaults.Upscaler.TileSize, "tile"),
                TileOverlap = ParseInt(cli.Get("overlap"), defaults.Upscaler.TileOverlap, "overlap"),
                NoiseLevel = cli.Get("noise") is { } noise ? ParseInt(noise, 0, "noise") : null,
                OutputFormatId = cli.Get("format") ?? FormatIds.Auto,
                OutputQuality = ParseInt(cli.Get("quality"), defaults.Upscaler.OutputQuality, "quality"),
                OutputDirectory = outputDirectory,
                CollisionPolicy = collision,
                FileNameSuffix = suffix
            };
            return new JobRequest
            {
                Operation = settings.Operation,
                Title = cli.Get("title") ?? "CLI image upscale",
                Settings = settings,
                Inputs = inputs
            };
        }

        if (command == "upscale" && subcommand == "video")
        {
            var imageModelId = cli.Get("image-model") ?? defaults.VideoUpscaler.ImageModelId;
            // Mirror the UI: scale follows the selected model's native scale
            // (VideoUpscalerDefaults has no ScaleFactor); fall back to x4plus, then 4.
            var defaultScale = ModelCatalog.Find(imageModelId)?.ScaleFactor
                               ?? ModelCatalog.Find("realesrgan-x4plus")?.ScaleFactor
                               ?? new VideoUpscaleSettings().ScaleFactor;
            var settings = new VideoUpscaleSettings
            {
                ImageModelId = imageModelId,
                InterpolationModelId = cli.Get("interpolation-model") ?? defaults.VideoUpscaler.InterpolationModelId,
                ScaleFactor = ParseInt(cli.Get("scale"), defaultScale, "scale"),
                EnableSuperResolution = !cli.Flags.Contains("no-super-resolution"),
                EnableInterpolation = cli.Flags.Contains("interpolate"),
                FrameRateMultiplier = ParseInt(cli.Get("fps-multiplier"), defaults.VideoUpscaler.FrameRateMultiplier, "fps-multiplier"),
                VideoBitrateKbps = ParseInt(cli.Get("bitrate"), defaults.VideoUpscaler.VideoBitrateKbps, "bitrate"),
                ExecutionProvider = ParseEnum(cli.Get("provider"), ExecutionProviderKind.Auto, "provider"),
                EnableTemporalStability = cli.Flags.Contains("temporal"),
                TemporalStabilityStrength = ParseInt(cli.Get("temporal-strength"), 50, "temporal-strength"),
                OutputDirectory = outputDirectory,
                CollisionPolicy = collision,
                FileNameSuffix = suffix
            };
            return new JobRequest
            {
                Operation = OperationKind.VideoUpscale,
                Title = cli.Get("title") ?? "CLI video upscale",
                Settings = settings,
                Inputs = inputs
            };
        }

        if (command == "ocr")
        {
            var settings = new OcrSettings
            {
                OcrModelId = cli.Get("model") ?? defaults.Ocr.ModelId,
                GeneratePdf = cli.Flags.Contains("pdf"),
                ReviewBeforeExport = false,
                ExecutionProvider = ParseEnum(cli.Get("provider"), ExecutionProviderKind.Auto, "provider"),
                DocumentName = cli.Get("name") ?? "ScannedDocument_OCR",
                OutputDirectory = outputDirectory,
                CollisionPolicy = collision,
                FileNameSuffix = suffix,
                PagePaths = inputs.Select(i => i.Path).ToList()
            };
            return new JobRequest
            {
                Operation = OperationKind.OcrDocument,
                Title = cli.Get("title") ?? "CLI OCR document",
                Settings = settings,
                Inputs = inputs
            };
        }

        if (command == "tools" && subcommand is "audio" or "image" or "video")
        {
            OperationSettings settings = subcommand switch
            {
                "audio" => BuildAudioToolSettings(cli, defaults, outputDirectory, collision, suffix),
                "image" => BuildImageToolSettings(cli, defaults, outputDirectory, collision, suffix),
                _ => BuildVideoToolSettings(cli, defaults, outputDirectory, collision, suffix)
            };
            return new JobRequest
            {
                Operation = settings.Operation,
                Title = cli.Get("title") ?? $"CLI {subcommand} tool",
                Settings = settings,
                Inputs = inputs
            };
        }

        throw new ArgumentException($"Unknown command: {command} {subcommand}");
    }

    private static ImageConversionSettings BuildImageSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix) => new()
    {
        OutputFormatId = cli.Get("format") ?? defaults.Converter.ImageFormatId,
        Quality = ParseInt(cli.Get("quality"), defaults.Converter.ImageQuality, "quality"),
        FlattenAnimation = cli.Flags.Contains("flatten"),
        PreserveMetadata = !cli.Flags.Contains("strip-metadata"),
        OutputDirectory = outputDirectory,
        CollisionPolicy = collision,
        FileNameSuffix = suffix,
        ResizeWidth = cli.Get("width") is { } w ? ParseInt(w, 0, "width") : null,
        ResizeHeight = cli.Get("height") is { } h ? ParseInt(h, 0, "height") : null,
        Resampling = ParseEnum(cli.Get("resampling"), ResamplingAlgorithm.Lanczos, "resampling")
    };

    private static AudioConversionSettings BuildAudioSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix)
    {
        var formatId = cli.Get("format") ?? defaults.Converter.AudioFormatId;
        var codecId = cli.Get("codec") ??
                      CodecCatalog.GetAudioCodecsForContainer(formatId)
                          .OrderBy(c => c.SortOrder)
                          .FirstOrDefault()?.Id ?? formatId;
        return new AudioConversionSettings
        {
            OutputFormatId = formatId,
            CodecId = codecId,
            EncoderId = cli.Get("encoder") ?? "",
            BitrateKbps = ParseInt(cli.Get("bitrate"), defaults.Converter.AudioBitrateKbps, "bitrate"),
            SampleRate = ParseInt(cli.Get("sample-rate"), 0, "sample-rate"),
            Channels = ParseInt(cli.Get("channels"), 0, "channels"),
            PreserveMetadata = !cli.Flags.Contains("strip-metadata"),
            OutputDirectory = outputDirectory,
            CollisionPolicy = collision,
            FileNameSuffix = suffix
        };
    }

    private static VideoConversionSettings BuildVideoSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix) => new()
    {
        ContainerFormatId = cli.Get("format") ?? cli.Get("container") ?? defaults.Converter.VideoContainerId,
        VideoCodecId = cli.Get("codec") ?? defaults.Converter.VideoCodecId,
        AudioCodecId = cli.Get("audio-codec") ?? defaults.Converter.VideoAudioCodecId,
        VideoBitrateKbps = ParseInt(cli.Get("bitrate"), 8000, "bitrate"),
        AudioBitrateKbps = ParseInt(cli.Get("audio-bitrate"), 192, "audio-bitrate"),
        QualityValue = ParseDouble(cli.Get("quality"), 23, "quality"),
        RateControlMode = cli.Get("bitrate") is null ? VideoRateControlMode.ConstantQuality : VideoRateControlMode.Bitrate,
        Preset = ParseEnum(cli.Get("preset"), ConversionPreset.Balanced, "preset"),
        SubtitleMode = ParseEnum(cli.Get("subtitles"), SubtitleMode.Copy, "subtitles"),
        OutputDirectory = outputDirectory,
        CollisionPolicy = collision,
        FileNameSuffix = suffix,
        PreserveMetadata = !cli.Flags.Contains("strip-metadata")
    };

    private static AudioToolSettings BuildAudioToolSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix)
    {
        var formatId = cli.Get("format") ?? "wav";
        var codecId = cli.Get("codec") ??
                      CodecCatalog.GetAudioCodecsForContainer(formatId)
                          .OrderBy(c => c.SortOrder)
                          .FirstOrDefault()?.Id ?? "pcm_s16le";
        return new AudioToolSettings
        {
            Tool = ParseEnum(cli.Get("tool"), AudioToolOperation.NormalizeLoudness, "tool"),
            OutputFormatId = formatId,
            CodecId = codecId,
            EncoderId = cli.Get("encoder") ?? "",
            BitrateKbps = ParseInt(cli.Get("bitrate"), 192, "bitrate"),
            SampleRate = ParseInt(cli.Get("sample-rate"), 0, "sample-rate"),
            Channels = ParseInt(cli.Get("channels"), 0, "channels"),
            TargetLufs = ParseDouble(cli.Get("target-lufs"), -16, "target-lufs"),
            TruePeakDb = ParseDouble(cli.Get("true-peak"), -1.5, "true-peak"),
            NoiseMethod = ParseEnum(cli.Get("noise-method"), NoiseReductionMethod.Spectral, "noise-method"),
            NoiseReductionDb = ParseDouble(cli.Get("noise-db"), 12, "noise-db"),
            TrimStartSeconds = ParseDouble(cli.Get("trim-start"), 0, "trim-start"),
            TrimEndSeconds = ParseDouble(cli.Get("trim-end"), 0, "trim-end"),
            OutputDirectory = outputDirectory,
            CollisionPolicy = collision,
            FileNameSuffix = suffix
        };
    }

    private static ImageToolSettings BuildImageToolSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix) => new()
    {
        Tool = ParseEnum(cli.Get("tool"), ImageToolOperation.Optimize, "tool"),
        OutputFormatId = cli.Get("format") ?? "webp",
        Quality = ParseInt(cli.Get("quality"), 86, "quality"),
        OutputDirectory = outputDirectory,
        CollisionPolicy = collision,
        FileNameSuffix = suffix
    };

    private static VideoToolSettings BuildVideoToolSettings(CommandLine cli, AppSettings defaults,
        string outputDirectory, CollisionPolicy collision, string suffix) => new()
    {
        Tool = ParseEnum(cli.Get("tool"), VideoToolOperation.Compress, "tool"),
        ContainerFormatId = cli.Get("format") ?? "mp4",
        VideoCodecId = cli.Get("codec") ?? "h264",
        AudioCodecId = cli.Get("audio-codec") ?? "aac",
        VideoBitrateKbps = ParseInt(cli.Get("bitrate"), 8000, "bitrate"),
        AudioBitrateKbps = ParseInt(cli.Get("audio-bitrate"), 128, "audio-bitrate"),
        TargetSizeMb = ParseDouble(cli.Get("target-size"), 25, "target-size"),
        TrimStartSeconds = ParseDouble(cli.Get("trim-start"), 0, "trim-start"),
        TrimEndSeconds = ParseDouble(cli.Get("trim-end"), 0, "trim-end"),
        OutputDirectory = outputDirectory,
        CollisionPolicy = collision,
        FileNameSuffix = suffix
    };

    private static int WriteResult(ProcessingJob job, bool json)
    {
        if (json)
        {
            var payload = new
            {
                jobId = job.Id,
                state = job.State.ToString(),
                operation = job.Operation.ToString(),
                success = job.State == JobState.Completed && job.FailedItems == 0,
                summary = job.BatchSummary,
                items = job.Items.Select(i => new
                {
                    input = i.InputPath,
                    output = i.OutputPath,
                    status = i.State.ToString(),
                    error = i.Error,
                    errorCategory = i.ErrorCategory,
                    requestedProvider = i.RequestedProvider,
                    actualProvider = i.ActualProvider,
                    warning = i.FallbackReason,
                    durationMs = i.Duration?.TotalMilliseconds
                })
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            Console.WriteLine($"{job.StateText}: {job.Title}");
            foreach (var item in job.Items)
            {
                Console.WriteLine($"  {item.StateText,-10} {item.InputPath} -> {item.OutputPath ?? "(no output)"}");
                if (!string.IsNullOrWhiteSpace(item.Error)) Console.WriteLine($"    {item.Error}");
                if (!string.IsNullOrWhiteSpace(item.ActualProvider))
                    Console.WriteLine($"    provider: {item.ActualProvider}");
            }
            Console.WriteLine(job.BatchSummary ?? job.ProgressText);
        }

        return job.State == JobState.Completed && job.FailedItems == 0 ? 0 : 1;
    }

    private static MediaCategory ParseCategory(string text) => text.ToLowerInvariant() switch
    {
        "image" or "images" => MediaCategory.Image,
        "audio" => MediaCategory.Audio,
        "video" => MediaCategory.Video,
        "document" or "documents" => MediaCategory.Document,
        "ocr" => MediaCategory.Image,
        "ebook" or "ebooks" or "e-book" or "e-books" => MediaCategory.Ebook,
        "archive" or "archives" => MediaCategory.Archive,
        _ => throw new ArgumentException($"Unknown category: {text}")
    };

    private static CollisionPolicy ParseCollision(string? text, string optionName) => text?.ToLowerInvariant() switch
    {
        null => CollisionPolicy.UniqueName,
        "skip" => CollisionPolicy.Skip,
        "overwrite" => CollisionPolicy.Overwrite,
        "unique" or "uniquename" => CollisionPolicy.UniqueName,
        _ => throw new CliUsageException($"Invalid value '{text}' for --{optionName}: expected one of: unique, skip, overwrite.")
    };

    private static T ParseEnum<T>(string? text, T fallback, string optionName) where T : struct, Enum
    {
        if (text is null) return fallback;
        if (CommandLine.IsDefinedEnumValue(typeof(T), text, out var parsed) && parsed is T value) return value;
        throw new CliUsageException($"Invalid value '{text}' for --{optionName}: expected one of: {string.Join(", ", Enum.GetNames<T>())}.");
    }

    private static int ParseInt(string? text, int fallback, string optionName)
    {
        if (text is null) return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
        throw new CliUsageException($"Invalid value '{text}' for --{optionName}: expected an integer.");
    }

    private static double ParseDouble(string? text, double fallback, string optionName)
    {
        if (text is null) return fallback;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)) return value;
        throw new CliUsageException($"Invalid value '{text}' for --{optionName}: expected a number.");
    }

    private static string GetVersion()
    {
        var informational = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational)
            ? typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "2.0.0"
            : informational.Split('+')[0];
    }

    private static string GetAssemblyVersion() =>
        typeof(Program).Assembly.GetName().Version?.ToString(3) ?? GetVersion();

    private static void PrintRootHelp(bool toError = false)
    {
        var writer = toError ? Console.Error : Console.Out;
        writer.WriteLine($"""
            PixelForge {GetAssemblyVersion()} command line

            Usage:
              pixelforge convert <images|audio|video|documents|ebooks|archives> --input <path> [options]
              pixelforge upscale image --input <path> [options]
              pixelforge upscale video --input <path> [options]
              pixelforge ocr --input <page-image> [options]
              pixelforge tools <audio|image|video> --tool <id> --input <path> [options]

            Global options:
              --data-dir <dir>       Use an isolated PixelForge profile
              --output-dir <dir>     Destination directory
              --output <dir>         Alias for --output-dir
              --input-dir <dir>      Scan a directory for inputs (repeatable)
              --format <id>          Target format
              --collision <mode>     unique (default), skip, overwrite
              --suffix <text>        Output filename suffix
              --recursive            Include nested files for directory inputs
              --flatten              Keep one frame/page from animated or multipage images
              --json                 Machine-readable result on stdout
              --verbose              Print exception details
              -h, --help             Command help
              -v, --version          Print version

            Examples:
              pixelforge convert images --input photo.png --format webp --quality 90 --output-dir out
              pixelforge convert audio --input song.wav --format flac --output-dir out
              pixelforge upscale image --input art.png --method ai --model realesrgan-x4plus --scale 4 --output-dir out
              pixelforge upscale video --input clip.mp4 --scale 4 --temporal --output-dir out
              pixelforge ocr --input page-1.png --input page-2.png --pdf --output-dir out
            """);
    }

    private static void PrintCommandHelp(IReadOnlyList<string> positionals)
    {
        if (positionals.Count >= 2 && positionals[0] == "convert")
        {
            Console.WriteLine($"""
                pixelforge convert {positionals[1]} [options]

                Required:
                  --input <path>       File or directory; repeat for multiple inputs

                Common options:
                  --format <id>        Target format (default depends on category)
                  --quality <number>   Image/video quality
                  --bitrate <kbps>     Audio/video bitrate
                  --codec <id>         Audio/video codec
                  --encoder <id>       Specific encoder where multiple exist
                  --output-dir <dir>   Destination directory
                  --recursive          Include nested directory inputs
                  --collision <mode>   unique, skip, overwrite
                  --suffix <text>      Output filename suffix
                  --strip-metadata     Remove metadata where supported
                  --flatten            Keep one frame/page from animated or multipage images
                  --json               JSON result on stdout
                  --verbose            Print exception details

                Archive-only:
                  --action <create|repackage|extract>
                  --compression <0-19>
                """);
            return;
        }

        if (positionals.Count >= 2 && positionals[0] == "upscale" && positionals[1] == "image")
        {
            Console.WriteLine("""
                pixelforge upscale image [options]

                Required:
                  --input <path>              File or directory; repeat for multiple inputs

                Options:
                  --method <ai|traditional>   Upscaling method (default ai)
                  --model <id>                AI model id
                  --algorithm <name>          Traditional resampling algorithm
                  --scale <number>            Scale factor
                  --provider <auto|cpu|directml|vulkan>
                  --tile <px> --overlap <px>  Tiling controls
                  --noise <0-3>               NCNN denoise level
                  --format <id> --quality <n> Output format and quality
                  --output-dir <dir>          Destination directory
                  --collision <mode>          unique, skip, overwrite
                  --suffix <text>             Output filename suffix
                  --json                      JSON result on stdout
                  --verbose                   Print exception details
                """);
            return;
        }

        if (positionals.Count >= 2 && positionals[0] == "upscale" && positionals[1] == "video")
        {
            Console.WriteLine("""
                pixelforge upscale video [options]

                Required:
                  --input <path>              File or directory; repeat for multiple inputs

                Options:
                  --image-model <id>          Frame super-resolution model
                  --interpolation-model <id>  RIFE model
                  --interpolate               Enable frame interpolation
                  --fps-multiplier <2-4>      Frame-rate multiplier
                  --temporal                  Enable temporal stability
                  --temporal-strength <0-100>
                  --scale <number>            Super-resolution scale factor
                  --bitrate <kbps>            Output video bitrate
                  --provider <auto|cpu|directml|vulkan>
                  --no-super-resolution       Disable frame super-resolution
                  --output-dir <dir>          Destination directory
                  --collision <mode>          unique, skip, overwrite
                  --suffix <text>             Output filename suffix
                  --json                      JSON result on stdout
                  --verbose                   Print exception details
                """);
            return;
        }

        if (positionals.Count >= 1 && positionals[0] == "ocr")
        {
            Console.WriteLine("""
                pixelforge ocr [options]

                Required:
                  --input <page-image>     Repeat for each page, in order

                Options:
                  --model <id>             OCR model id
                  --pdf                    Also generate a PDF
                  --review                 Not available headless; use the desktop app
                  --provider <auto|cpu|directml>
                  --name <document-name>  DOCX base name
                  --output-dir <dir>      Destination directory
                  --json                  JSON result on stdout
                """);
            return;
        }

        if (positionals.Count >= 2 && positionals[0] == "tools" && positionals[1] == "audio")
        {
            Console.WriteLine("""
                pixelforge tools audio --tool <id> [options]

                Required:
                  --input <path>       File or directory; repeat for multiple inputs
                  --tool <id>          Audio tool id, for example NormalizeLoudness

                Options:
                  --format <id>        Target format (default wav)
                  --output-dir <dir>   Destination directory
                  --target-lufs <db> --true-peak <db>
                  --noise-method <spectral|rnnoise> --noise-db <db>
                  --trim-start <seconds> --trim-end <seconds>
                  --collision <mode> --suffix <text>
                  --json               JSON result on stdout
                  --verbose            Print exception details
                """);
            return;
        }

        if (positionals.Count >= 2 && positionals[0] == "tools" && positionals[1] == "image")
        {
            Console.WriteLine("""
                pixelforge tools image --tool <id> [options]

                Required:
                  --input <path>       File or directory; repeat for multiple inputs
                  --tool <id>          Image tool id, for example Optimize

                Options:
                  --format <id>        Target format
                  --quality <number>   Output quality where supported
                  --output-dir <dir>   Destination directory
                  --collision <mode> --suffix <text>
                  --json               JSON result on stdout
                  --verbose            Print exception details
                """);
            return;
        }

        if (positionals.Count >= 2 && positionals[0] == "tools" && positionals[1] == "video")
        {
            Console.WriteLine("""
                pixelforge tools video --tool <id> [options]

                Required:
                  --input <path>       File or directory; repeat for multiple inputs
                  --tool <id>          Video tool id, for example VideoTrim

                Options:
                  --format <id>        Target container/format
                  --bitrate <kbps> --audio-bitrate <kbps> --target-size <mb>
                  --trim-start <seconds> --trim-end <seconds>
                  --output-dir <dir>   Destination directory
                  --collision <mode> --suffix <text>
                  --json               JSON result on stdout
                  --verbose            Print exception details
                """);
            return;
        }

        PrintRootHelp();
    }
}

internal sealed class CliUsageException(string message) : Exception(message);

internal sealed class CommandLine
{
    private static readonly HashSet<string> FlagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "version", "json", "verbose", "recursive", "overwrite", "strip-metadata",
        "pdf", "review", "interpolate", "temporal", "no-super-resolution", "flatten"
    };

    private static readonly HashSet<string> CommonValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "input", "input-dir", "output-dir", "output", "data-dir", "title", "suffix", "collision"
    };

    private static readonly HashSet<string> CommonFlagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "version", "json", "verbose", "recursive", "overwrite"
    };

    private static readonly HashSet<string> IntOptionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "scale", "tile", "overlap", "noise", "bitrate", "audio-bitrate", "compression",
        "width", "height", "sample-rate", "channels", "fps-multiplier", "temporal-strength"
    };

    private static readonly HashSet<string> DoubleOptionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "target-lufs", "true-peak", "noise-db", "trim-start", "trim-end", "target-size"
    };

    private readonly Dictionary<string, List<string>> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = [];
    private readonly List<string> _flagOrder = [];
    public List<string> Positionals { get; } = [];
    public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Errors => _errors;
    public string? Error => _errors.Count > 0 ? _errors[0] : null;

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help") { result.AddFlag("help"); continue; }
            if (arg is "-v" or "--version") { result.AddFlag("version"); continue; }
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                result.Positionals.Add(arg);
                continue;
            }

            var token = arg[2..];
            string? value = null;
            var equals = token.IndexOf('=');
            if (equals >= 0)
            {
                value = token[(equals + 1)..];
                token = token[..equals];
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                result._errors.Add($"Invalid option: {arg}");
                continue;
            }

            if (FlagNames.Contains(token))
            {
                if (value is null) { result.AddFlag(token); continue; }
                if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) { result.AddFlag(token); continue; }
                if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) { continue; }
                result._errors.Add($"Invalid value '{value}' for --{token}: expected a flag without a value, or true/false.");
                continue;
            }

            if (value is null)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    result._errors.Add($"Option --{token} requires a value.");
                    continue;
                }
                value = args[++i];
            }

            if (!result._options.TryGetValue(token, out var list))
                result._options[token] = list = [];
            list.Add(value);
        }

        result.Validate();
        return result;
    }

    private void AddFlag(string token)
    {
        if (Flags.Add(token)) _flagOrder.Add(token);
    }

    private void Validate()
    {
        string? command = Positionals.Count > 0 ? Positionals[0].ToLowerInvariant() : null;
        var knownCommand = command is "convert" or "upscale" or "ocr" or "tools";
        var subcommand = CanonicalSubcommand(command);

        var allowedValues = knownCommand ? AllowedValueOptions(command!) : GlobalValueOptions();
        var allowedFlags = knownCommand ? AllowedFlagNames(command!) : FlagNames;

        foreach (var flag in _flagOrder)
        {
            if (!allowedFlags.Contains(flag))
                _errors.Add($"Unknown option: --{flag}");
        }

        foreach (var (name, values) in _options)
        {
            if (!allowedValues.Contains(name))
            {
                _errors.Add($"Unknown option: --{name}");
                continue;
            }

            foreach (var value in values)
                ValidateValue(command, subcommand, name, value);
        }
    }

    private string? CanonicalSubcommand(string? command)
    {
        if (command == "ocr") return "ocr";
        if (Positionals.Count < 2) return null;
        var sub = Positionals[1].ToLowerInvariant();
        return command switch
        {
            "convert" => sub switch
            {
                "image" or "images" => "image",
                "audio" => "audio",
                "video" => "video",
                "document" or "documents" => "document",
                "ebook" or "ebooks" or "e-book" or "e-books" => "ebook",
                "archive" or "archives" => "archive",
                _ => null
            },
            "upscale" => sub is "image" or "video" ? sub : null,
            "tools" => sub is "audio" or "image" or "video" ? sub : null,
            _ => null
        };
    }

    private static HashSet<string> AllowedValueOptions(string command)
    {
        var allowed = new HashSet<string>(CommonValueOptions, StringComparer.OrdinalIgnoreCase);
        switch (command)
        {
            case "convert":
                allowed.UnionWith(new[]
                {
                    "format", "quality", "bitrate", "audio-bitrate", "codec", "audio-codec", "encoder",
                    "container", "width", "height", "sample-rate", "channels", "preset", "subtitles",
                    "resampling", "action", "compression"
                });
                break;
            case "upscale":
                allowed.UnionWith(new[]
                {
                    "format", "method", "model", "algorithm", "scale", "provider", "tile", "overlap",
                    "noise", "quality", "image-model", "interpolation-model", "fps-multiplier",
                    "bitrate", "temporal-strength"
                });
                break;
            case "ocr":
                allowed.UnionWith(new[] { "model", "provider", "name" });
                break;
            case "tools":
                allowed.UnionWith(new[]
                {
                    "format", "codec", "encoder", "bitrate", "audio-bitrate", "quality", "sample-rate",
                    "channels", "tool", "target-lufs", "true-peak", "noise-method", "noise-db",
                    "trim-start", "trim-end", "target-size"
                });
                break;
        }

        return allowed;
    }

    private static HashSet<string> GlobalValueOptions()
    {
        var allowed = AllowedValueOptions("convert");
        allowed.UnionWith(AllowedValueOptions("upscale"));
        allowed.UnionWith(AllowedValueOptions("ocr"));
        allowed.UnionWith(AllowedValueOptions("tools"));
        return allowed;
    }

    private static HashSet<string> AllowedFlagNames(string command)
    {
        var allowed = new HashSet<string>(CommonFlagNames, StringComparer.OrdinalIgnoreCase);
        switch (command)
        {
            case "convert":
                allowed.UnionWith(new[] { "flatten", "strip-metadata" });
                break;
            case "upscale":
                allowed.UnionWith(new[] { "interpolate", "temporal", "no-super-resolution" });
                break;
            case "ocr":
                allowed.UnionWith(new[] { "pdf", "review" });
                break;
        }

        return allowed;
    }

    private void ValidateValue(string? command, string? subcommand, string name, string value)
    {
        if (IntOptionNames.Contains(name))
        {
            if (!IsValidInteger(value))
                _errors.Add($"Invalid value '{value}' for --{name}: expected an integer.");
            return;
        }

        if (DoubleOptionNames.Contains(name))
        {
            if (!IsValidNumber(value))
                _errors.Add($"Invalid value '{value}' for --{name}: expected a number.");
            return;
        }

        switch (name.ToLowerInvariant())
        {
            case "quality":
                // Integer except for convert video, where it is a double (CRF).
                if (command == "convert" && subcommand == "video")
                {
                    if (!IsValidNumber(value))
                        _errors.Add($"Invalid value '{value}' for --{name}: expected a number.");
                }
                else if (subcommand == "image")
                {
                    if (!IsValidInteger(value))
                        _errors.Add($"Invalid value '{value}' for --{name}: expected an integer.");
                }
                else if (!IsValidInteger(value) && !IsValidNumber(value))
                {
                    _errors.Add($"Invalid value '{value}' for --{name}: expected a number.");
                }

                break;
            case "method":
                RequireEnum<UpscaleMethod>(name, value);
                break;
            case "algorithm":
            case "resampling":
                RequireEnum<ResamplingAlgorithm>(name, value);
                break;
            case "provider":
                RequireEnum<ExecutionProviderKind>(name, value);
                break;
            case "preset":
                RequireEnum<ConversionPreset>(name, value);
                break;
            case "subtitles":
                RequireEnum<SubtitleMode>(name, value);
                break;
            case "action":
                RequireEnum<ArchiveAction>(name, value);
                break;
            case "noise-method":
                RequireEnum<NoiseReductionMethod>(name, value);
                break;
            case "collision":
                if (value.ToLowerInvariant() is not ("unique" or "uniquename" or "skip" or "overwrite"))
                    _errors.Add($"Invalid value '{value}' for --{name}: expected one of: unique, skip, overwrite.");
                break;
            case "tool":
                if (command == "tools" && subcommand == "audio")
                    RequireEnum<AudioToolOperation>(name, value);
                else if (command == "tools" && subcommand == "image")
                    RequireEnum<ImageToolOperation>(name, value);
                else if (command == "tools" && subcommand == "video")
                    RequireEnum<VideoToolOperation>(name, value);
                else if (!IsDefinedEnumValue(typeof(AudioToolOperation), value, out _) &&
                         !IsDefinedEnumValue(typeof(ImageToolOperation), value, out _) &&
                         !IsDefinedEnumValue(typeof(VideoToolOperation), value, out _))
                    _errors.Add($"Invalid value '{value}' for --{name}: expected a tool id for tools audio, image or video.");
                break;
        }
    }

    private void RequireEnum<T>(string name, string value) where T : struct, Enum
    {
        if (!IsDefinedEnumValue(typeof(T), value, out _))
            _errors.Add($"Invalid value '{value}' for --{name}: expected one of: {string.Join(", ", Enum.GetNames<T>())}.");
    }

    internal static bool IsDefinedEnumValue(Type type, string text, out object? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text) || text.Contains(','))
            return false;
        if (!Enum.TryParse(type, text.Trim(), true, out value) || value is null)
            return false;
        return Enum.IsDefined(type, value);
    }

    private static bool IsValidInteger(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool IsValidNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number);

    public string? Get(string name) => _options.TryGetValue(name, out var values) ? values[^1] : null;
    public IReadOnlyList<string> GetAll(string name) => _options.TryGetValue(name, out var values) ? values : [];
}
