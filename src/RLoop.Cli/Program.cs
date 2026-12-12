using System.Diagnostics;
using System.Text.Json;
using RLoop.Core;
using RLoop.Core.Plugins;
using RLoop.Flux;
using RLoop.Flux.Deployer;
using RLoop.ResoniteLink;

namespace RLoop.Cli;

public static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        // A plugin call is separated from the raw argv before the built-in parser can consume or reject any token.
        PluginInvocation? plugin;
        try { plugin = PluginCommandDispatch.Parse(args); }
        catch (RLoopException ex) { return ReportPluginHostError(ex); }
        if (plugin is not null) return await RunPluginCommand(plugin);

        var parsed = ParsedArguments.Parse(args);
        using var output = new OutputWriter(parsed.Has("json"), parsed.Has("brief"));
        using var userCancellation = new CancellationTokenSource();
        CancellationTokenSource? commandCancellation = null;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; userCancellation.Cancel(); };
        try
        {
            if (parsed.Option("report") is { } reportPath) output.OpenReport(reportPath);
            if (parsed.Has("version") || parsed.Positionals.Count == 1 &&
                parsed.Positionals[0].Equals("version", StringComparison.OrdinalIgnoreCase))
            {
                var version = ProductVersion();
                output.Success(new { name = "resoloop", version }, writer => writer.WriteLine(version));
                return ExitCodes.Success;
            }

            if (parsed.Positionals.Count == 0 || parsed.Has("help") || parsed.Positionals[0] is "help" or "-h")
            {
                PrintHelp(Console.Out, parsed.Positionals.Count > 1 ? parsed.Positionals[1] : null);
                return ExitCodes.Success;
            }

            // A plugin command allows only --project before its name, so any other name that reaches the built-in
            // parser is unknown; reject it before ResoniteLink discovery or connection.
            if (!BuiltinCommandCatalog.IsBuiltin(parsed.Positionals[0]))
                throw new RLoopException("UNKNOWN_COMMAND", $"Unknown command '{parsed.Positionals[0]}'.", ExitCodes.InvalidArguments,
                    suggestions:
                    [
                        "Run resoloop help to list commands.",
                        "A plugin command takes only --project DIR before its name: resoloop [--project DIR] PLUGIN_COMMAND [ARGUMENTS...]."
                    ]);

            if (parsed.Positionals[0].Equals("init", StringComparison.OrdinalIgnoreCase))
            {
                if (parsed.Positionals.Count > 2)
                    throw new RLoopException("UNEXPECTED_ARGUMENT", "resoloop init accepts at most one target directory.", ExitCodes.InvalidArguments);
                var target = parsed.Positionals.Count > 1 ? parsed.Positionals[1] : Environment.CurrentDirectory;
                var result = ProjectInitializer.Initialize(target, ProductVersion(), BuiltinCommandCatalog.Reservations);
                output.Success(result, writer =>
                {
                    writer.WriteLine($"initialized {result.RootDirectory}");
                    foreach (var path in result.Created) writer.WriteLine($"  created   {path}");
                    foreach (var path in result.Unchanged) writer.WriteLine($"  unchanged {path}");
                    writer.WriteLine("next:");
                    foreach (var step in result.NextSteps) writer.WriteLine($"  {step}");
                });
                return ExitCodes.Success;
            }

            if (parsed.Positionals[0].Equals("skills", StringComparison.OrdinalIgnoreCase))
            {
                if (!parsed.Positional(1, "skills subcommand").Equals("sync", StringComparison.OrdinalIgnoreCase))
                    throw UnknownCommand(string.Join(' ', parsed.Positionals));
                if (parsed.Has("check") == parsed.Has("update"))
                    throw new RLoopException("SKILL_SYNC_MODE_REQUIRED",
                        "skills sync requires exactly one of --check or --update.", ExitCodes.InvalidArguments);
                if (parsed.Positionals.Count > 3)
                    throw new RLoopException("UNEXPECTED_ARGUMENT", "skills sync accepts at most one target directory.", ExitCodes.InvalidArguments);
                var target = parsed.Positionals.Count > 2 ? parsed.Positionals[2] : Environment.CurrentDirectory;
                var result = BundledSkillManager.Sync(target, parsed.Has("update"), ProductVersion(), BuiltinCommandCatalog.Reservations);
                if (!result.Synchronized)
                    throw new RLoopException("SKILL_SYNC_REQUIRED", "Bundled skills or their lock need synchronization.",
                        ExitCodes.ValidationFailed, new Dictionary<string, object?> { ["report"] = result },
                        ["Review the reported paths, then run resoloop skills sync --update."]);
                output.Success(result, writer =>
                {
                    writer.WriteLine($"skills {result.Mode}: synchronized={result.Synchronized}");
                    foreach (var skill in result.Skills) writer.WriteLine($"  {skill.Status,-20} {skill.Path}");
                });
                return ExitCodes.Success;
            }

            if (parsed.Positionals[0].Equals("plugin", StringComparison.OrdinalIgnoreCase))
            {
                PluginManagementCommands.Run(parsed, output, ProductVersion());
                return ExitCodes.Success;
            }

            if (parsed.Positionals.Count >= 2 && parsed.Positionals[0] == "uix" && parsed.Positionals[1] == "recipe")
            {
                RunUixRecipe(parsed, output);
                return ExitCodes.Success;
            }

            if (parsed.Positionals[0] is "schema" or "manifest")
            {
                var command = parsed.Positional(1, "subcommand");
                if (parsed.Positionals[0] == "schema")
                {
                    if (command == "list" && parsed.Positionals.Count == 2) output.Success(AuthoringSchema.List());
                    else if (command == "describe" && parsed.Positionals.Count == 3) output.Success(AuthoringSchema.Describe(parsed.Positionals[2]));
                    else throw UnknownCommand(string.Join(' ', parsed.Positionals));
                }
                else
                {
                    if (command != "scaffold" || parsed.Positionals.Count != 2) throw UnknownCommand(string.Join(' ', parsed.Positionals));
                    var kind = parsed.Option("kind") ?? "document";
                    object value = kind switch
                    {
                        "document" => AuthoringSchema.Scaffold(parsed.Option("key") ?? "panel"),
                        "provider" => AuthoringSchema.Provider(parsed.RequireOption("key"), parsed.RequireOption("type")),
                        _ => throw new RLoopException("INVALID_OPTION", "--kind must be document or provider.", ExitCodes.InvalidArguments)
                    };
                    var path = AuthoringSchema.WriteNew(value, parsed.RequireOption("output"));
                    output.Success(new { kind, output = path, note = kind == "provider" ? "Append this node to children; fill caller-owned fields and reference $component:" + parsed.Option("key") : "Empty structural document; add caller-owned UI and adjust or auto-frame the camera." });
                }
                return ExitCodes.Success;
            }

            var cliConfig = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["url"] = parsed.Option("url"), ["timeout"] = parsed.Option("timeout"),
                ["command-timeout"] = parsed.Option("command-timeout"),
                ["flux-executable"] = parsed.Option("flux-executable"), ["flux-deployer"] = parsed.Option("flux-deployer"),
                ["library-path"] = parsed.Option("library-path"), ["log-path"] = parsed.Option("log-path"),
                ["screenshots-dir"] = parsed.Option("screenshots-dir"),
                ["blender-executable"] = parsed.Option("blender-executable"),
                ["texture-transfer"] = parsed.Option("texture-transfer")
            };
            var isDoctor = parsed.Positionals[0].Equals("doctor", StringComparison.OrdinalIgnoreCase);
            string? doctorProject = null;
            if (isDoctor && parsed.Option("project") is { } requestedProject)
            {
                try { doctorProject = PluginRegistry.FindProjectRoot(requestedProject, Environment.CurrentDirectory); }
                catch (RLoopException ex)
                {
                    return WriteDoctorReport(output, null, [PluginDoctorChecks.ProjectFailure(ex)]);
                }
            }
            var resolution = ConfigResolver.Resolve(doctorProject ?? Environment.CurrentDirectory, cliConfig);
            commandCancellation = CancellationTokenSource.CreateLinkedTokenSource(userCancellation.Token);
            commandCancellation.CancelAfter(TimeSpan.FromSeconds(resolution.Config.CommandTimeoutSeconds));
            var commandToken = commandCancellation.Token;
            if (parsed.Has("verbose")) Console.Error.WriteLine(JsonSerializer.Serialize(new { configSources = resolution.Sources }));

            if (parsed.Positionals[0] == "bundle")
                return await RunBundle(parsed, output, resolution.Config, commandToken);

            if (parsed.Positionals[0].Equals("discover", StringComparison.OrdinalIgnoreCase))
            {
                if (parsed.Positionals.Count != 1)
                    throw new RLoopException("UNEXPECTED_ARGUMENT", "discover takes no positional arguments.", ExitCodes.InvalidArguments);
                var seconds = parsed.IntOption("discovery-seconds", SessionDiscovery.DefaultSeconds, 1, 60);
                var sessions = await new ResoniteSessionDiscovery().DiscoverAsync(TimeSpan.FromSeconds(seconds), commandToken);
                output.Success(new { durationSeconds = seconds, count = sessions.Count, sessions }, writer =>
                {
                    if (sessions.Count == 0) writer.WriteLine("No ResoniteLink sessions discovered. Enable ResoniteLink in the intended world or use an explicit URL.");
                    foreach (var session in sessions) writer.WriteLine($"{session.Url}  {session.SessionId}  {session.SessionName}");
                });
                return ExitCodes.Success;
            }

            if (parsed.Positionals[0].Equals("blender", StringComparison.OrdinalIgnoreCase))
                return await RunBlender(parsed, output, resolution.Config, commandToken);

            var config = doctorProject is null ? resolution.Config : DoctorProjectPaths(resolution, doctorProject);
            var flux = new FluxProcessTool(config.FluxExecutable ?? "flux-sdk", new FluxSdkDeployer());
            if (isDoctor)
                return await RunDoctor(parsed, output, config, flux, doctorProject, commandToken);
            if (parsed.Positionals[0].Equals("flux", StringComparison.OrdinalIgnoreCase))
                return await RunFlux(parsed, output, resolution.Config, flux, commandToken);
            if (parsed.Positionals[0].Equals("logs", StringComparison.OrdinalIgnoreCase))
                return RunLogs(parsed, output, resolution.Config);
            if (parsed.Positionals[0].Equals("validate", StringComparison.OrdinalIgnoreCase) && !parsed.Has("strict"))
            {
                var validation = await ApplyDocumentValidator.ValidateAsync(
                    ApplyDocument.Load(parsed.Positional(1, "Apply file")), cancellationToken: commandToken);
                ApplyDocumentValidator.ThrowIfInvalid(validation);
                output.Success(validation);
                return ExitCodes.Success;
            }
            if (parsed.Positionals[0].Equals("type", StringComparison.OrdinalIgnoreCase) &&
                parsed.Positional(1, "type subcommand").Equals("specialize", StringComparison.OrdinalIgnoreCase))
            {
                var openGeneric = parsed.Positional(2, "Open generic type");
                if (parsed.Positionals.Count < 4)
                    throw new RLoopException("ARGUMENT_REQUIRED", "At least one generic type argument is required.", ExitCodes.InvalidArguments);
                var typeArguments = parsed.Positionals.Skip(3).ToArray();
                var specialized = GenericTypeName.Specialize(openGeneric, typeArguments);
                output.Success(new { openGeneric, arguments = typeArguments, specialized }, writer => writer.WriteLine(specialized));
                return ExitCodes.Success;
            }
            if (parsed.Positionals[0].Equals("scene", StringComparison.OrdinalIgnoreCase))
            {
                if (!parsed.Positional(1, "scene subcommand").Equals("summary", StringComparison.OrdinalIgnoreCase))
                    throw UnknownCommand(string.Join(' ', parsed.Positionals));
                var summary = await SceneArtifactService.SummarizeAsync(ApplyDocument.Load(parsed.Positional(2, "Apply file")), commandToken);
                if (parsed.Option("output") is { } summaryPath)
                {
                    summaryPath = Path.GetFullPath(summaryPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(summaryPath)!);
                    await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }) + "\n", commandToken);
                }
                output.Success(summary);
                return ExitCodes.Success;
            }
            if (parsed.Positionals[0].Equals("capture", StringComparison.OrdinalIgnoreCase))
            {
                var document = ApplyDocument.Load(parsed.Positional(1, "Apply file"));
                if (parsed.Has("camera") == parsed.Has("frame"))
                    throw new RLoopException("CAPTURE_MODE_REQUIRED", "Use exactly one of --camera BOOKMARK or --frame SLOT.", ExitCodes.InvalidArguments);
                if (!parsed.Has("frame") && new[] { "view", "margin", "fov" }.Any(parsed.Has))
                    throw new RLoopException("INVALID_OPTION", "--view/--margin/--fov require --frame.", ExitCodes.InvalidArguments);
                var camera = parsed.Option("camera") ?? "auto-frame";
                var explicitCaptureOutput = parsed.Option("output");
                var captureOutput = explicitCaptureOutput ?? (parsed.Has("frame") ? null : document.Cameras?.GetValueOrDefault(camera)?.Output);
                if (string.IsNullOrWhiteSpace(captureOutput))
                    throw new RLoopException("CAPTURE_OUTPUT_REQUIRED", "--output is required unless the camera bookmark declares output.", ExitCodes.InvalidArguments);
                if (!Path.IsPathFullyQualified(captureOutput))
                    captureOutput = explicitCaptureOutput is not null || document.SourcePath is null
                        ? Path.GetFullPath(captureOutput)
                        : Path.GetFullPath(captureOutput, Path.GetDirectoryName(document.SourcePath)!);
                int? width = parsed.Option("width") is null ? null : parsed.IntOption("width", 1280, 64, 8192);
                int? height = parsed.Option("height") is null ? null : parsed.IntOption("height", 720, 64, 8192);
                CaptureArtifact result;
                if (parsed.Has("frame") && Path.GetExtension(captureOutput).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                    throw new RLoopException("CAPTURE_FRAME_LIVE_REQUIRED", "--frame uses live Canvas geometry and requires .jpg/.png output.", ExitCodes.InvalidArguments);
                if (Path.GetExtension(captureOutput).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                    result = await SceneArtifactService.CaptureAsync(document, camera, captureOutput, width, height, commandToken);
                else
                {
                    var captureUri = await ResolveConnectionUrlAsync(parsed, resolution.Config, commandToken);
                    if (!captureUri.IsLoopback && resolution.Config.ScreenshotsDirectory is null)
                        throw new RLoopException("CAPTURE_DIRECTORY_REQUIRED", "Remote Resonite requires --screenshots-dir pointing to its locally accessible screenshot export folder.", ExitCodes.InvalidArguments);
                    var screenshots = resolution.Config.ScreenshotsDirectory ?? ScreenshotDirectoryResolver.ResolveDefault();
                    await using var captureClient = new ResoniteLinkClientAdapter(TimeSpan.FromSeconds(resolution.Config.TimeoutSeconds), ReflectionCacheFrom(parsed));
                    await captureClient.ConnectAsync(captureUri, TimeSpan.FromSeconds(resolution.Config.TimeoutSeconds), commandToken);
                    CanvasFrame? framing = null;
                    if (parsed.Option("frame") is { } frame)
                    {
                        var frameWorld = new WorldService(captureClient);
                        var slotId = await frameWorld.ResolveSlotSelectorAsync(frame, document.ResolveStatePath(parsed.Option("state")), commandToken);
                        framing = await CanvasFraming.ObserveAsync(captureClient, slotId, parsed.Option("view") ?? "front",
                            width ?? 1280, height ?? 720, parsed.FloatOption("fov", 60, 5, 170), parsed.FloatOption("margin", 1.1f, 1, 3), commandToken);
                        document = document with { Cameras = new Dictionary<string, ApplyCameraSpec> { [camera] = framing.Camera } };
                    }
                    result = await new LiveCaptureService(captureClient).CaptureAsync(document, camera, captureOutput,
                        screenshots, width, height, parsed.IntOption("capture-timeout", 60, 1, 600), commandToken);
                    result = result with { Framing = framing };
                }
                output.Success(result, writer => writer.WriteLine($"captured {result.Format} {result.Width}x{result.Height} -> {result.Output}"));
                return ExitCodes.Success;
            }

            var uri = await ResolveConnectionUrlAsync(parsed, resolution.Config, commandToken);
            await using var client = new ResoniteLinkClientAdapter(TimeSpan.FromSeconds(resolution.Config.TimeoutSeconds), ReflectionCacheFrom(parsed));
            await client.ConnectAsync(uri, TimeSpan.FromSeconds(resolution.Config.TimeoutSeconds), commandToken);
            var world = new WorldService(client, GeneratedContentMetadata.SourceForVersion(ProductVersion()),
                ConfigResolver.TextureTransferOf(resolution.Config));
            await RunResonite(parsed, output, client, world, commandToken);
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (!userCancellation.IsCancellationRequested)
        {
            var error = new RLoopException("COMMAND_TIMEOUT", "The command exceeded its configured deadline.", ExitCodes.Timeout,
                suggestions: ["Increase --command-timeout only after checking progress and Resonite responsiveness."]);
            output.Error(error);
            return error.ExitCode;
        }
        catch (OperationCanceledException)
        {
            var error = new RLoopException("CANCELLED", "Operation was cancelled.", ExitCodes.OperationFailed);
            output.Error(error);
            return error.ExitCode;
        }
        catch (RLoopException ex) when (ex.Code == "APPLY_CANCELLED" &&
                                             commandCancellation?.IsCancellationRequested == true &&
                                             !userCancellation.IsCancellationRequested)
        {
            var error = new RLoopException("COMMAND_TIMEOUT",
                "The apply command exceeded its configured deadline; completed operations were checkpointed.",
                ExitCodes.Timeout, ex.Context,
                ["Re-run the same apply command to resume, or increase --command-timeout after checking Resonite responsiveness."], ex);
            output.Error(error);
            return error.ExitCode;
        }
        catch (RLoopException ex)
        {
            output.Error(ex);
            return ex.ExitCode;
        }
        catch (Exception ex)
        {
            var wrapped = new RLoopException("UNEXPECTED_ERROR", ex.Message, ExitCodes.OperationFailed,
                parsed.Has("verbose") ? new Dictionary<string, object?> { ["exception"] = ex.ToString() } : null,
                ["Re-run with --verbose and inspect stderr."], ex);
            output.Error(wrapped);
            return wrapped.ExitCode;
        }
        finally
        {
            commandCancellation?.Dispose();
        }
    }

    private static void RunUixRecipe(ParsedArguments args, OutputWriter output)
    {
        var operation = args.Positional(2, "recipe operation (list, describe, export)");
        if (operation == "list" && args.Positionals.Count == 3)
        {
            using var resolver = OpenRecipeResolver(args);
            output.Success(UixRecipes.List(resolver).Select(recipe => new { recipe.Name, recipe.Prototype, recipe.Purpose }));
        }
        else if (operation == "describe" && args.Positionals.Count == 4)
        {
            var name = args.Positional(3, "recipe name");
            using var resolver = name.Contains(':') ? OpenRecipeResolver(args) : null;
            output.Success(UixRecipes.Describe(name, resolver));
        }
        else if (operation == "export" && args.Positionals.Count == 4)
        {
            var name = args.Positional(3, "recipe name");
            using var resolver = name.Contains(':') ? OpenRecipeResolver(args) : null;
            output.Success(new { name, output = UixRecipes.Export(name, args.RequireOption("output"), resolver), prototype = UixRecipes.Describe(name, resolver).Prototype });
        }
        else throw UnknownCommand("uix recipe: use list, describe NAME, or export NAME --output NEW_FILE.json");
    }

    // The plugin recipes of the selected project; null when no project is found and none was named explicitly.
    private static PluginRecipeResolver? OpenRecipeResolver(ParsedArguments args)
    {
        var explicitProject = args.Option("project");
        try
        {
            var root = PluginRegistry.FindProjectRoot(explicitProject, Environment.CurrentDirectory);
            return new PluginRecipeResolver(new PluginRegistry(root, ProductVersion(), BuiltinCommandCatalog.Reservations));
        }
        catch (RLoopException ex) when (ex.Code == "PLUGIN_PROJECT_NOT_FOUND" && explicitProject is null)
        {
            return null;
        }
    }

    private static async Task<int> RunPluginCommand(PluginInvocation invocation)
    {
        try
        {
            return await PluginCommandDispatch.RunAsync(invocation, PluginDispatchContext.Current(ProductVersion()), CancellationToken.None);
        }
        catch (RLoopException ex) { return ReportPluginHostError(ex); }
        catch (OperationCanceledException)
        {
            return ReportPluginHostError(new RLoopException("CANCELLED", "Operation was cancelled.", ExitCodes.OperationFailed));
        }
        catch (Exception ex)
        {
            return ReportPluginHostError(new RLoopException("UNEXPECTED_ERROR", ex.Message, ExitCodes.OperationFailed,
                suggestions: ["Re-run the plugin command and inspect stderr."], innerException: ex));
        }
    }

    // Tokens after the plugin command name belong to the plugin, so the host never switches to JSON output here.
    private static int ReportPluginHostError(RLoopException error)
    {
        using var output = new OutputWriter(false);
        output.Error(error);
        return error.ExitCode;
    }

    private static async Task<int> RunBlender(ParsedArguments args, OutputWriter output, RLoopConfig config, CancellationToken token)
    {
        var command = args.Positional(1, "blender subcommand").ToLowerInvariant();
        if (command is not ("find" or "run" or "export")) throw UnknownCommand("blender " + command);
        if (args.Positionals.Count != (command == "find" ? 2 : 3))
            throw new RLoopException("INVALID_ARGUMENT", "Use blender find, blender run SCRIPT.py, or blender export FILE.blend.", ExitCodes.InvalidArguments);
        var location = BlenderDiscovery.Resolve(config.BlenderExecutable);
        if (command == "find")
        {
            var version = await BlenderProcess.RunAsync(location.Executable, ["--version"], token);
            output.Success(new { location.Executable, location.Source, version = version.StandardOutput.Split('\n')[0].Trim() });
        }
        else if (command == "run")
        {
            var script = Path.GetFullPath(args.Positional(2, "Python script"));
            if (!File.Exists(script)) throw new RLoopException("BLENDER_SCRIPT_NOT_FOUND", $"File not found: {script}", ExitCodes.NotFound);
            var blend = args.Option("blend");
            if (blend is not null && !File.Exists(blend)) throw new RLoopException("BLENDER_SOURCE_NOT_FOUND", $"File not found: {blend}", ExitCodes.NotFound);
            output.Success(await BlenderProcess.RunAsync(location.Executable, BlenderProcess.ScriptArguments(script, blend, args.Options("arg")), token));
        }
        else
        {
            var source = args.Positional(2, "Blend file");
            output.Success(await BlenderExport.ExportAsync(location.Executable, source, args.RequireOption("output"),
                args.Option("name") ?? Path.GetFileNameWithoutExtension(source), args.RequireOption("parent"), args.Option("collection"), token,
                args.Has("preserve-hierarchy"), args.Has("pack-pbr"), args.Has("legacy-root-providers")));
        }
        return ExitCodes.Success;
    }

    private static Task<Uri> ResolveConnectionUrlAsync(ParsedArguments args, RLoopConfig config, CancellationToken token) =>
        SessionDiscovery.ResolveUrlAsync(config, new ResoniteSessionDiscovery(),
            args.IntOption("discovery-seconds", SessionDiscovery.DefaultSeconds, 1, 60), args.Option("session"), token);

    private static RLoopConfig DoctorProjectPaths(ConfigResolution resolution, string projectRoot)
    {
        var projectFile = Path.Combine(projectRoot, ConfigResolver.ProjectFileName);
        string? FromProject(string key, string? value) =>
            value is not null && resolution.Sources.GetValueOrDefault(key) == projectFile
                ? Path.GetFullPath(value, projectRoot) : value;

        var config = resolution.Config;
        var managedData = config.ResoniteManagedDataPath;
        try
        {
            managedData = FromProject("resoniteManagedDataPath", managedData);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Keep the configured value so the optional managed-data checks can report the invalid path.
        }
        return config with
        {
            ResoniteLogPath = FromProject("resoniteLogPath", config.ResoniteLogPath),
            ResoniteManagedDataPath = managedData,
            FluxExecutable = config.FluxExecutable is { } executable && Path.GetFileName(executable) != executable
                ? FromProject("fluxExecutable", executable) : config.FluxExecutable
        };
    }

    private static async Task<int> RunDoctor(ParsedArguments args, OutputWriter output, RLoopConfig config, IFluxTool flux,
        string? projectRoot, CancellationToken cancellationToken)
    {
        var checks = new List<DoctorCheck>();
        Uri? uri = null;
        try
        {
            uri = await ResolveConnectionUrlAsync(args, config, cancellationToken);
            checks.Add(new DoctorCheck("resonite-link-url", "pass", true, uri.ToString()));
        }
        catch (RLoopException ex)
        {
            checks.Add(new DoctorCheck("resonite-link-url", "fail", true, ex.Message, ex.Suggestions.FirstOrDefault()));
        }

        SessionInfo? session = null;
        if (uri is not null)
        {
            try
            {
                await using var client = new ResoniteLinkClientAdapter(TimeSpan.FromSeconds(config.TimeoutSeconds), ReflectionCacheFrom(args));
                await client.ConnectAsync(uri, TimeSpan.FromSeconds(config.TimeoutSeconds), cancellationToken);
                session = await client.GetSessionInfoAsync(cancellationToken);
                checks.Add(new DoctorCheck("resonite-connection", "pass", true,
                    $"Connected to Resonite {session.ResoniteVersion ?? "unknown"} through ResoniteLink {session.ResoniteLinkVersion ?? "unknown"}."));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                checks.Add(new DoctorCheck("resonite-connection", "fail", true, ex.Message,
                    "Confirm that ResoniteLink is enabled in the target world and refresh the current port."));
            }
        }

        FluxToolStatus? fluxStatus = null;
        try
        {
            var status = await flux.GetStatusAsync(cancellationToken);
            fluxStatus = status;
            if (!status.Available)
                checks.Add(new DoctorCheck("flux-sdk", "warning", false, $"'{status.Executable}' is not available.",
                    "Install Papaltine.FluxSDK 1.11.0 when ProtoFlux development is needed."));
            else if (FluxCompatibility.Check(status.Version) is { Compatible: false } compatibility)
                checks.Add(new DoctorCheck("flux-sdk", "warning", false, $"{status.Executable} {status.Version}", compatibility.Message));
            else
                checks.Add(new DoctorCheck("flux-sdk", "pass", false, $"{status.Executable} {status.Version ?? "(version unknown)"}"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheck("flux-sdk", "warning", false, ex.Message,
                "Check RESOLOOP_FLUX_EXECUTABLE or install Papaltine.FluxSDK 1.11.0."));
        }

        checks.Add(await ManagedDataCheckAsync(config.ResoniteManagedDataPath, fluxStatus, flux, cancellationToken));
        checks.Add(FluxNodeComparisonCheck(config.ResoniteManagedDataPath, session is not null));
        checks.Add(PathCheck("resonite-log", config.ResoniteLogPath,
            "Set RESONITE_LOG_PATH when resoloop logs is needed."));

        checks.AddRange(await PluginDoctorChecks.RunAsync(projectRoot, Environment.CurrentDirectory, ProductVersion(),
            PluginDispatchContext.Current(ProductVersion()).Environment, cancellationToken));

        return WriteDoctorReport(output, ConfigResolver.FindProjectConfigPath(projectRoot ?? Environment.CurrentDirectory), checks);
    }

    private static int WriteDoctorReport(OutputWriter output, string? projectConfig, IReadOnlyList<DoctorCheck> checks)
    {
        var report = new DoctorReport(
            checks.Where(check => check.Required).All(check => check.Status == "pass"),
            Environment.CurrentDirectory,
            projectConfig,
            checks);
        output.Success(report, writer =>
        {
            foreach (var check in report.Checks)
            {
                writer.WriteLine($"[{check.Status}] {check.Name}: {check.Message}");
                if (check.Suggestion is not null) writer.WriteLine($"  next: {check.Suggestion}");
            }
            writer.WriteLine(report.Ready ? "ready: core Resonite development can start" : "not ready: resolve required checks above");
        });
        return ExitCodes.Success;
    }

    private static DoctorCheck PathCheck(string name, string? path, string suggestion)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new DoctorCheck(name, "warning", false, "Not configured.", suggestion);
        try
        {
            var fullPath = Path.GetFullPath(path);
            return File.Exists(fullPath) || Directory.Exists(fullPath)
                ? new DoctorCheck(name, "pass", false, fullPath)
                : new DoctorCheck(name, "warning", false, $"Configured path does not exist: {fullPath}", suggestion);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new DoctorCheck(name, "warning", false, $"Configured path is invalid: {ex.Message}", suggestion);
        }
    }

    private static async Task<DoctorCheck> ManagedDataCheckAsync(string? path, FluxToolStatus? fluxStatus,
        IFluxTool flux, CancellationToken cancellationToken)
    {
        try
        {
            if (fluxStatus?.Available != true)
                return new DoctorCheck("resonite-managed-data", "warning", false,
                    string.IsNullOrWhiteSpace(path)
                        ? "Not configured, and Flux-SDK availability was not confirmed."
                        : $"Configured path was not probed because Flux-SDK availability was not confirmed: {Path.GetFullPath(path)}.",
                    "Install Flux-SDK or set RESONITE_MANAGED_DATA_PATH before ProtoFlux work.");
            var probe = await FluxManagedDataProbe.RunAsync(flux, path, cancellationToken);
            if (probe.Success)
                return new DoctorCheck("resonite-managed-data", "pass", false,
                    probe.AutoDiscovery
                        ? $"Not explicitly configured; Flux-SDK auto-discovery succeeded. {probe.Message}"
                        : $"Configured path resolved successfully: {probe.LibraryPath}. {probe.Message}");
            var pathSuggestion = probe.AutoDiscovery
                ? "Set RESONITE_MANAGED_DATA_PATH or --library-path to the active Resonite managed DLL directory."
                : "Correct RESONITE_MANAGED_DATA_PATH or --library-path, or remove the configured path to retry Flux-SDK auto-discovery.";
            return new DoctorCheck("resonite-managed-data", "warning", false,
                probe.AutoDiscovery
                    ? $"Not explicitly configured; Flux-SDK auto-discovery failed: {probe.Message}"
                    : $"Configured path failed the Flux-SDK check/build probe: {probe.LibraryPath}. {probe.Message}",
                pathSuggestion + " For full output, use the same SDK, environment, and library path to run " +
                "resoloop flux check <file.pg> --json with a small existing .pg file. " +
                "Read error.context.stdout and error.context.stderr if it fails. " +
                "If doctor used --project DIR, run from DIR or pass the effective --library-path as an absolute path.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new DoctorCheck("resonite-managed-data", "warning", false,
                $"Flux-SDK check/build probe could not run: {ex.Message}",
                "Check the Flux-SDK installation and RESONITE_MANAGED_DATA_PATH.");
        }
    }

    private static async Task RunResonite(ParsedArguments args, OutputWriter output, IResoniteClient client,
        WorldService world, CancellationToken cancellationToken)
    {
        var command = args.Positionals[0].ToLowerInvariant();
        switch (command)
        {
            case "status":
            case "ping":
            {
                var sw = Stopwatch.StartNew();
                var info = await client.GetSessionInfoAsync(cancellationToken);
                sw.Stop();
                var data = new { info.Url, info.Connected, info.ResoniteVersion, info.ResoniteLinkVersion,
                    connectionId = info.UniqueSessionId, connectionIdScope = "ResoniteLink connection; do not use as a stable world identity",
                    latencyMs = sw.Elapsed.TotalMilliseconds };
                output.Success(data, w => w.WriteLine($"connected {info.Url} | Resonite {info.ResoniteVersion} | Link {info.ResoniteLinkVersion} | {sw.Elapsed.TotalMilliseconds:0.0} ms"));
                break;
            }
            case "hierarchy":
            {
                var depth = args.IntOption("depth", 2, -1, 64);
                var root = await world.ResolveSlotSelectorAsync(args.Option("under") ?? "Root", args.Option("state"), cancellationToken);
                var slot = await client.GetSlotAsync(root, depth, args.Has("include-components") && !args.Has("summary"), cancellationToken);
                if (args.Has("summary"))
                    output.Success(HierarchySummary.FromSlot(slot, args.Has("include-components")), w => OutputWriter.Hierarchy(w, slot));
                else output.Success(slot, w => OutputWriter.Hierarchy(w, slot));
                break;
            }
            case "find":
            {
                var under = args.Option("under");
                if (under?.StartsWith('$') == true)
                    under = await world.ResolveSlotSelectorAsync(under, args.Option("state"), cancellationToken);
                var matches = await world.FindAsync(args.Option("name"), args.Has("exact"), args.Option("component"),
                    args.IntOption("depth", 8, -1, 64), cancellationToken,
                    new FindOptions(under, args.Has("direct-children"), args.Has("exclude-reference-only")));
                output.Success(matches, w => { foreach (var x in matches) w.WriteLine($"{x.Id}\t{x.Path}\t{string.Join(", ", x.Components.Select(c => c.Type))}"); });
                break;
            }
            case "observe":
            {
                var result = await world.ObserveAsync(args.Positionals.Skip(1).ToArray(), args.RequireOption("state"), cancellationToken);
                output.Success(result);
                break;
            }
            case "inspect":
            {
                var slotSelector = await world.ResolveSlotSelectorAsync(args.Positional(1, "Slot ID, path, or $slot:key"),
                    args.Option("state"), cancellationToken);
                var componentFilter = args.Option("component");
                var memberFilter = args.Option("member");
                if (args.Has("components-only") || componentFilter is not null || memberFilter is not null)
                {
                    var components = await world.InspectComponentsAsync(slotSelector,
                        args.IntOption("depth", 1, 0, 64), componentFilter, memberFilter,
                        args.Has("exclude-reference-only"), cancellationToken);
                    output.Success(new { count = components.Count, components }, writer =>
                    {
                        foreach (var item in components) writer.WriteLine($"{item.Component.Id}\t{item.SlotPath}\t{item.Component.Type}");
                    });
                }
                else
                {
                    var slot = await world.InspectAsync(slotSelector,
                        args.IntOption("depth", 1, 0, 64), args.Has("members"), cancellationToken,
                        args.Has("exclude-reference-only"));
                    output.Success(slot);
                }
                break;
            }
            case "slot": await RunSlot(args, output, client, world, cancellationToken); break;
            case "component": await RunComponent(args, output, client, world, cancellationToken); break;
            case "type": await RunType(args, output, client, cancellationToken); break;
            case "import":
            {
                if (args.Positionals.Count != 2)
                    throw new RLoopException("ARGUMENT_REQUIRED", "import requires one exact content Slot selector and --output NEW_DIRECTORY.", ExitCodes.InvalidArguments);
                var result = await new ExistingContentService(client).ImportAsync(args.Positional(1, "Content Slot"),
                    args.RequireOption("output"), args.IntOption("max-slots", 50_000, 1, 250_000),
                    ApplyOptionsFrom(args, output).Progress, cancellationToken, splitSlots: args.IntOption("split-slots", 0, 0, 4096));
                output.Success(result, w => w.WriteLine($"imported {result.Slots} Slots / {result.Components} Components without world changes -> {result.Manifest}"));
                break;
            }
            case "apply":
            {
                var document = ApplyDocument.Load(args.Positional(1, "Apply file"));
                var result = await world.ApplyAsync(document, ApplyOptionsFrom(args, output), cancellationToken);
                output.Success(result, w => w.WriteLine($"applied slot {result.SlotId} (created={result.Created}, slots added={result.SlotsCreated}, slots updated={result.SlotsUpdated}, slots unchanged={result.SlotsUnchanged}, components added={result.ComponentsAdded}, updated={result.ComponentsUpdated}, unchanged={result.ComponentsUnchanged})"));
                break;
            }
            case "diff":
            case "plan":
            {
                var result = await world.PlanApplyAsync(ApplyDocument.Load(args.Positional(1, "Apply file")),
                    ApplyOptionsFrom(args, output), cancellationToken);
                var filters = new[] { "changes-only", "creates-only", "deletes-only", "summary" }.Where(args.Has).ToArray();
                if (filters.Length > 1)
                    throw new RLoopException("PLAN_FILTER_CONFLICT", "Use only one plan output filter at a time.", ExitCodes.InvalidArguments,
                        new Dictionary<string, object?> { ["filters"] = filters });
                var displayed = args.Has("summary") ? [] : args.Has("changes-only") ? result.Changes :
                    args.Has("creates-only") ? result.Operations.Where(operation => operation.Action == "create").ToArray() :
                    args.Has("deletes-only") ? result.Operations.Where(operation => operation.Action == "delete").ToArray() : result.Operations;
                var response = new
                {
                    result.Valid, result.SchemaVersion, result.OwnershipKey, result.StateFile,
                    connectionId = result.SessionId,
                    connectionIdScope = "ResoniteLink connection; stable keys and paths are used across connections",
                    operations = displayed,
                    changes = result.Changes,
                    result.Creates, result.Updates, result.NoOps, result.Renames, result.Deletes, result.Atomic, result.Recovery, result.Warnings,
                    metrics = args.Has("profile") ? (client as IResoniteClientDiagnostics)?.SnapshotMetrics() : null
                };
                output.Success(response, w =>
                {
                    foreach (var warning in result.Warnings) w.WriteLine($"warning {warning.Code} {warning.Path}: {warning.Message}");
                    foreach (var operation in displayed)
                        w.WriteLine($"{operation.Action,-7} {operation.Kind,-9} {operation.Path}");
                    w.WriteLine($"creates={result.Creates} updates={result.Updates} renames={result.Renames} deletes={result.Deletes} no-ops={result.NoOps}");
                    w.WriteLine($"atomic={result.Atomic}; recovery={result.Recovery}");
                }, args.Has("brief") ? BriefOutput.Plan(result, filters.Length == 0 ? result.Changes : displayed) : null);
                break;
            }
            case "validate":
            {
                var validation = await world.ValidateApplyAsync(ApplyDocument.Load(args.Positional(1, "Apply file")), true, cancellationToken);
                ApplyDocumentValidator.ThrowIfInvalid(validation);
                output.Success(validation);
                break;
            }
            case "test":
            {
                if (args.Has("probe")) RequireYes(args, "test --probe");
                var report = await world.TestAsync(ApplyDocument.Load(args.Positional(1, "Apply file")),
                    ApplyOptionsFrom(args, output), args.Has("probe"), cancellationToken);
                if (!report.Passed)
                    throw new RLoopException("APPLY_TEST_FAILED", $"{report.PassedCount}/{report.Total} tests passed.", ExitCodes.ValidationFailed,
                        new Dictionary<string, object?> { ["report"] = report });
                output.Success(report, writer =>
                {
                    writer.WriteLine($"verification={report.Verification}");
                    foreach (var test in report.Tests) writer.WriteLine($"{(test.Passed ? "PASS" : "FAIL")} {test.Name} ({(test.StructuralOnly ? "structural-only" : "runtime")})");
                });
                break;
            }
            case "uix":
            {
                var sub = args.Positional(1, "uix subcommand").ToLowerInvariant();
                if (sub != "audit" || args.Positionals.Count != 3) throw UnknownCommand("uix " + sub);
                var root = await world.ResolveSlotSelectorAsync(args.Positional(2, "UIX root"), args.Option("state"), cancellationToken);
                var report = await UixAuditService.InspectAsync(client, root, args.IntOption("depth", 6, 0, 32),
                    args.IntOption("max-slots", 256, 1, 4096), cancellationToken);
                if (!report.Valid || args.Has("strict") && report.Issues.Count > 0)
                    throw new RLoopException("UIX_AUDIT_FAILED", "UIX audit found structural issues or incomplete evidence.",
                        ExitCodes.ValidationFailed, new Dictionary<string, object?> { ["report"] = report });
                output.Success(report);
                break;
            }
            case "item":
            {
                var sub = args.Positional(1, "item subcommand").ToLowerInvariant();
                if (sub != "audit") throw UnknownCommand($"item {sub}");
                var externals = args.Options("allow-external");
                var stableSelectors = externals.Where(value => value.StartsWith('$')).ToList();
                var state = stableSelectors.Count > 0 ? args.RequireOption("state") : args.Option("state");
                var rootSelector = args.Positional(2, "Item root Slot ID, path, or $slot:key");
                var stableRoot = !string.IsNullOrWhiteSpace(state) &&
                    StableSelectorSyntax.TryParse(rootSelector, out var rootSyntax) && rootSyntax!.Kind == "slot";
                if (stableRoot) stableSelectors.Add(rootSelector);
                var stableReferences = stableSelectors.Count > 0
                    ? await world.ResolveStableReferencesAsync(state!, stableSelectors, cancellationToken) : null;
                var allowed = new List<string>();
                foreach (var value in externals)
                {
                    if (value.StartsWith('$')) allowed.Add(stableReferences![value].Id);
                    else if (value.StartsWith("Root", StringComparison.OrdinalIgnoreCase))
                        allowed.Add(await world.ResolveSlotIdAsync(value, cancellationToken));
                    else allowed.Add(value);
                }
                var auditRoot = stableRoot ? stableReferences![rootSelector].Id :
                    await world.ResolveSlotSelectorAsync(rootSelector, state, cancellationToken);
                var report = await world.AuditItemAsync(auditRoot, allowed,
                    args.Has("strict"), args.Options("allow-external-role"), cancellationToken);
                if (!report.Portable)
                    throw new RLoopException("ITEM_NOT_PORTABLE", $"Item root '{report.RootName}' contains references that will not travel with it.",
                        ExitCodes.ValidationFailed, new Dictionary<string, object?> { ["report"] = report },
                        ["Move required Slots, Components, and Flux modules below the saved Grabbable root, or explicitly allow a runtime context dependency."]);
                output.Success(report, writer =>
                {
                    writer.WriteLine($"portable={report.Portable} slots={report.Slots} components={report.Components} references={report.References}");
                    foreach (var issue in report.Issues) writer.WriteLine($"{issue.Severity,-7} {issue.Code} {issue.Member} -> {issue.TargetId}");
                });
                break;
            }
            case "tool":
            {
                var sub = args.Positional(1, "tool subcommand").ToLowerInvariant();
                if (sub != "audit") throw UnknownCommand($"tool {sub}");
                var toolRoot = await world.ResolveSlotSelectorAsync(
                    args.Positional(2, "Tool root Slot ID, path, or $slot:key"), args.Option("state"), cancellationToken);
                var report = await world.AuditToolAsync(toolRoot, args.IntOption("depth", 16, 1, 64),
                    cancellationToken: cancellationToken);
                if (!report.Valid)
                    throw new RLoopException("TOOL_AUDIT_FAILED",
                        $"Tool root '{report.RootName}' failed RawDataTool/GripPose geometry checks.",
                        ExitCodes.ValidationFailed, new Dictionary<string, object?> { ["report"] = report },
                        ["Correct TipReference and make each GripPose local +Z point toward the tip, then audit again."]);
                output.Success(report, writer =>
                {
                    writer.WriteLine($"valid={report.Valid} structuralOnly={report.StructuralOnly} grips={report.GripPoses.Count}");
                    foreach (var grip in report.GripPoses)
                        writer.WriteLine($"{grip.HandSide,-7} dot={grip.Dot:F3} aligned={grip.Aligned} {grip.SlotPath}");
                });
                break;
            }
            default: throw UnknownCommand(string.Join(' ', args.Positionals));
        }
    }

    private static async Task RunSlot(ParsedArguments args, OutputWriter output, IResoniteClient client, WorldService world, CancellationToken ct)
    {
        var sub = args.Positional(1, "slot subcommand").ToLowerInvariant();
        switch (sub)
        {
            case "create":
            {
                var parent = await world.ResolveSlotSelectorAsync(args.Option("parent") ?? "Root", args.Option("state"), ct);
                var result = await client.CreateSlotAsync(new SlotCreateRequest(parent, args.RequireOption("name"),
                    ParseVector(args, "position"), ParseQuaternion(args, "rotation"), ParseVector(args, "scale"), args.Option("id")), ct);
                var generatedContentComponentId = await world.EnsureGeneratedContentTagAsync(result, ct);
                output.Success(new { id = result, parentId = parent, name = args.Option("name"), generatedContentComponentId },
                    w => w.WriteLine(result));
                break;
            }
            case "set":
            {
                var id = await world.ResolveSlotSelectorAsync(args.Positional(2, "Slot ID, path, or $slot:key"), args.Option("state"), ct);
                if (args.Option("name") is null && args.Option("position") is null && args.Option("rotation") is null && args.Option("scale") is null)
                    throw new RLoopException("UPDATE_EMPTY", "slot set requires at least one of --name, --position, --rotation, or --scale.", ExitCodes.InvalidArguments);
                await client.UpdateSlotAsync(new SlotUpdateRequest(id, args.Option("name"), ParseVector(args, "position"), ParseQuaternion(args, "rotation"), ParseVector(args, "scale")), ct);
                output.Success(new { id, updated = true });
                break;
            }
            case "delete":
            {
                RequireYes(args, "slot delete");
                var id = await world.ResolveSlotSelectorAsync(args.Positional(2, "Slot ID, path, or $slot:key"), args.Option("state"), ct);
                if (id == "Root") throw new RLoopException("ROOT_DELETE_FORBIDDEN", "World Root cannot be deleted.", ExitCodes.ValidationFailed);
                await client.DeleteSlotAsync(id, ct);
                output.Success(new { id, deleted = true });
                break;
            }
            default: throw UnknownCommand($"slot {sub}");
        }
    }

    private static async Task RunComponent(ParsedArguments args, OutputWriter output, IResoniteClient client, WorldService world, CancellationToken ct)
    {
        var sub = args.Positional(1, "component subcommand").ToLowerInvariant();
        switch (sub)
        {
            case "list":
            {
                var slotId = await world.ResolveSlotSelectorAsync(args.Positional(2, "Slot ID, path, or $slot:key"), args.Option("state"), ct);
                output.Success(await world.ListComponentsAsync(slotId, ct));
                break;
            }
            case "inspect":
            {
                var componentId = await world.ResolveComponentSelectorAsync(args.Positional(2, "Component ID or $component:key"), args.Option("state"), ct);
                output.Success(await client.GetComponentAsync(componentId, ct));
                break;
            }
            case "add":
            {
                var slotId = await world.ResolveSlotSelectorAsync(args.Positional(2, "Slot ID, path, or $slot:key"), args.Option("state"), ct);
                var type = args.Positional(3, "Component type");
                var fields = ParseAssignments(args.Options("set"));
                var result = await client.AddComponentAsync(slotId, type, fields, ct);
                output.Success(result, w => w.WriteLine(result.Id));
                break;
            }
            case "set":
            {
                var componentId = await world.ResolveComponentSelectorAsync(args.Positional(2, "Component ID or $component:key"), args.Option("state"), ct);
                var member = args.Positional(3, "Member name");
                var value = args.Positional(4, "Member value");
                await client.SetComponentMemberAsync(componentId, member, value, ct);
                output.Success(new { componentId, member, value, updated = true });
                break;
            }
            case "remove":
            {
                RequireYes(args, "component remove");
                var componentId = await world.ResolveComponentSelectorAsync(args.Positional(2, "Component ID or $component:key"), args.Option("state"), ct);
                await client.RemoveComponentAsync(componentId, ct);
                output.Success(new { componentId, removed = true });
                break;
            }
            default: throw UnknownCommand($"component {sub}");
        }
    }

    private static async Task RunType(ParsedArguments args, OutputWriter output, IResoniteClient client, CancellationToken ct)
    {
        var sub = args.Positional(1, "type subcommand").ToLowerInvariant();
        if (sub is "query" or "check")
        {
            if (args.Positionals.Count != 2 || args.Has("manifest") && args.Has("request") ||
                sub == "query" && args.Has("manifest"))
                throw new RLoopException("INVALID_ARGUMENT", "Use type query --request FILE, type check --request FILE, or type check --manifest FILE.", ExitCodes.InvalidArguments);
            if (sub == "check" && args.Option("manifest") is { } manifest)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var diagnostics = client as IResoniteClientDiagnostics;
                if (args.Has("profile")) diagnostics?.ResetMetrics();
                var validation = await ApplyDocumentValidator.ValidateAsync(ApplyDocument.Load(manifest), client, ct);
                ApplyDocumentValidator.ThrowIfInvalid(validation);
                output.Success(new { validation.Valid, verified = true, validation.Strict, validation.Slots, validation.Components,
                    validation.References, validation.Issues, elapsedMs = timer.Elapsed.TotalMilliseconds,
                    profile = args.Has("profile") ? diagnostics?.SnapshotMetrics() : null });
                return;
            }
            var report = await ReflectionQuery.RunAsync(client, ReflectionRequest.Load(args.RequireOption("request")),
                check: sub == "check", profile: args.Has("profile"), ct: ct);
            if (!report.Complete)
                throw new RLoopException("REFLECTION_CHECK_FAILED", "One or more requested members or contracts did not match.", ExitCodes.ValidationFailed,
                    new Dictionary<string, object?> { ["result"] = report });
            output.Success(report, briefData: sub == "check" ? BriefOutput.Reflection(report) : report);
            return;
        }
        var query = args.Positional(2, sub == "search" ? "Search query" : "Type name");
        switch (sub)
        {
            case "search":
            {
                var types = await client.SearchComponentTypesAsync(query, args.IntOption("limit", 50, 1, 500), ct);
                output.Success(types, w => { foreach (var type in types) w.WriteLine(type); });
                break;
            }
            case "describe":
            {
                if (args.Option("member") is { } memberName)
                {
                    var component = await client.DescribeComponentTypeAsync(query, ct);
                    var reflectedType = ReflectedMemberType.ValueType(component, memberName);
                    output.Success(new { componentType = component.FullTypeName, member = memberName,
                        valueType = reflectedType, definition = await client.DescribeTypeAsync(reflectedType, ct) });
                    break;
                }
                try { output.Success(await client.DescribeComponentTypeAsync(query, ct)); }
                catch (RLoopException ex) when (ex.Code == "COMPONENT_TYPE_NOT_FOUND") { output.Success(await client.DescribeTypeAsync(query, ct)); }
                break;
            }
            case "specialize":
            {
                if (args.Positionals.Count < 4)
                    throw new RLoopException("ARGUMENT_REQUIRED", "At least one generic type argument is required.", ExitCodes.InvalidArguments);
                var specialized = GenericTypeName.Specialize(query, args.Positionals.Skip(3).ToArray());
                output.Success(new { openGeneric = query, arguments = args.Positionals.Skip(3).ToArray(), specialized }, writer => writer.WriteLine(specialized));
                break;
            }
            default: throw UnknownCommand($"type {sub}");
        }
    }

    private static async Task<int> RunFlux(ParsedArguments args, OutputWriter output, RLoopConfig config, IFluxTool flux, CancellationToken ct)
    {
        var sub = args.Positional(1, "flux subcommand").ToLowerInvariant();
        if (sub == "validate-manifest")
        {
            var validation = FluxManifestOrchestrator.ValidateManifest(args.Positional(2, "Flux manifest"));
            var compatibility = FluxRuntimeCompatibility.CheckManifest(validation.Manifest,
                args.Option("resonite-version"), args.Option("flux-version"));
            if (compatibility.Count > 0)
                FluxRuntimeCompatibility.ThrowIfKnownIncompatible(validation.Manifest,
                    args.Option("resonite-version"), args.Option("flux-version"));
            output.Success(validation, writer =>
            {
                writer.WriteLine($"valid manifest {validation.Manifest}");
                foreach (var module in validation.Modules)
                    writer.WriteLine($"  {module.Name,-24} ports={module.Ports} bindings={module.Bindings} source={module.Source}");
            });
            return ExitCodes.Success;
        }
        if (sub == "status") { output.Success(await flux.GetStatusAsync(ct)); return ExitCodes.Success; }
        if (sub == "node")
        {
            if (flux is not FluxProcessTool process)
                throw new RLoopException("FLUX_NODE_CATALOG_UNAVAILABLE", "The configured Flux tool does not expose node metadata.", ExitCodes.ExternalToolFailed);
            var operation = args.Positional(2, "flux node subcommand").ToLowerInvariant();
            var query = args.Positional(3, "node query");
            var cacheDirectory = args.Option("cache") ?? Path.Combine(Environment.CurrentDirectory, ".resoloop", "cache", "flux-nodes");
            var catalog = await FluxNodeCatalog.GetOrCreateAsync(process,
                args.Option("library-path") ?? config.ResoniteManagedDataPath, cacheDirectory, args.Has("refresh"), ct);
            if (operation == "search")
            {
                var limit = args.IntOption("limit", 50, 1, 500);
                var matches = catalog.Nodes.Where(node => node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                                          node.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                                          node.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(node => node.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(node => node.Name, StringComparer.Ordinal).ThenBy(node => node.FullName, StringComparer.Ordinal)
                    .Take(limit).ToArray();
                output.Success(new { query, count = matches.Length, catalog.FluxSdkVersion, catalog.LibraryIdentity, catalog.CachePath, nodes = matches },
                    writer => { foreach (var node in matches) writer.WriteLine($"{node.Name,-36} {node.FullName}"); });
                return ExitCodes.Success;
            }
            if (operation == "describe")
            {
                var matches = catalog.Nodes.Where(node => node.FullName.Equals(query, StringComparison.Ordinal) ||
                                                          node.Name.Equals(query, StringComparison.Ordinal)).ToArray();
                if (matches.Length == 0)
                    throw new RLoopException("FLUX_NODE_NOT_FOUND", $"Flux node '{query}' was not found.", ExitCodes.NotFound,
                        suggestions: ["Use 'resoloop flux node search <query>' to discover exact names and full identities."]);
                output.Success(new { query, count = matches.Length, catalog.FluxSdkVersion, catalog.LibraryIdentity, catalog.CachePath, nodes = matches },
                    writer =>
                    {
                        foreach (var node in matches)
                        {
                            writer.WriteLine(node.FullName);
                            if (node.Inputs.Count > 0) writer.WriteLine("  inputs: " + string.Join(", ", node.Inputs.Select(port => $"{port.Name}: {port.Type}")));
                            if (node.Outputs.Count > 0) writer.WriteLine("  outputs: " + string.Join(", ", node.Outputs.Select(port => $"{port.Name}: {port.Type}")));
                            if (node.Globals.Count > 0) writer.WriteLine("  globals: " + string.Join(", ", node.Globals.Select(port => $"{port.Name}: {port.Type}")));
                        }
                    });
                return ExitCodes.Success;
            }
            throw UnknownCommand($"flux node {operation}");
        }
        if (sub == "deploy-manifest" || sub == "watch" && args.Positional(2, "Flux source or manifest").EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var manifestPath = Path.GetFullPath(args.Positional(2, "Flux manifest"));
            var manifest = FluxManifestOrchestrator.Inspect(manifestPath);
            var uri = await ResolveConnectionUrlAsync(args, config, ct);
            await using var client = new ResoniteLinkClientAdapter(TimeSpan.FromSeconds(config.TimeoutSeconds), ReflectionCacheFrom(args));
            await client.ConnectAsync(uri, TimeSpan.FromSeconds(config.TimeoutSeconds), ct);
            var world = new WorldService(client, GeneratedContentMetadata.SourceForVersion(ProductVersion()));
            var currentSession = await client.GetSessionInfoAsync(ct);
            var fluxStatus = await flux.GetStatusAsync(ct);
            FluxRuntimeCompatibility.ThrowIfKnownIncompatible(manifestPath, currentSession.ResoniteVersion, fluxStatus.Version);
            var parentSelector = args.Option("parent") ?? manifest.Parent ?? "Root";
            var statePath = FluxManifestOrchestrator.ResolveWorldStatePath(manifestPath,
                args.Option("state"), manifest.WorldState, Environment.CurrentDirectory);
            var stableParent = parentSelector.StartsWith("$slot:", StringComparison.Ordinal);
            var bindingModules = manifest.Modules.Where(module => module.Bindings is { Count: > 0 }).ToArray();
            if (string.IsNullOrWhiteSpace(statePath))
            {
                if (stableParent)
                    throw new RLoopException("FLUX_WORLD_STATE_REQUIRED", "A Flux parent using $slot:key requires worldState in the manifest or --state.", ExitCodes.ValidationFailed);
                if (bindingModules.FirstOrDefault() is { } firstModule)
                    throw new RLoopException("FLUX_WORLD_STATE_REQUIRED",
                        $"Module '{firstModule.Name}' declares bindings and requires worldState in the manifest or --state.", ExitCodes.ValidationFailed);
            }
            var stableSelectors = new List<string>();
            if (stableParent) stableSelectors.Add(parentSelector);
            stableSelectors.AddRange(bindingModules.SelectMany(module => module.Bindings!.Values.Select(binding => binding.Target)));
            var stableReferences = stableSelectors.Count > 0
                ? await world.ResolveStableReferencesAsync(statePath!, stableSelectors, ct) : null;
            var parentId = stableParent ? stableReferences![parentSelector].Id : await world.ResolveSlotIdAsync(parentSelector, ct);

            var resolvedBindings = new Dictionary<string, FluxResolvedModuleBindings>(StringComparer.Ordinal);
            foreach (var module in bindingModules)
            {
                var bindings = new List<FluxResolvedBinding>();
                foreach (var binding in module.Bindings!)
                {
                    var target = stableReferences![binding.Value.Target];
                    bindings.Add(new FluxResolvedBinding(binding.Key, binding.Value.Mode, binding.Value.Target,
                        target.Id, target.Kind, target.Type));
                }
                resolvedBindings[module.Name] = new FluxResolvedModuleBindings(bindings);
            }
            var orchestrator = new FluxManifestOrchestrator(flux);
            async Task<string?> ResolveModuleSlot(FluxModuleSpec module, CancellationToken cancellationToken)
            {
                var parent = await client.GetSlotAsync(parentId, 1, false, cancellationToken);
                var names = new[] { module.Module.Replace('\\', '/') + ".pg", FluxManifestOrchestrator.ModuleChildName(module) }
                    .Distinct(StringComparer.Ordinal).ToArray();
                var matches = parent.Children.Where(child => names.Contains(child.Name, StringComparer.Ordinal)).ToArray();
                if (matches.Length > 1)
                    throw new RLoopException("FLUX_MODULE_SLOT_AMBIGUOUS",
                        $"Module '{module.Name}' matched multiple direct children below '{parentId}'.",
                        ExitCodes.ValidationFailed,
                        new Dictionary<string, object?> { ["module"] = module.Name, ["ids"] = matches.Select(match => match.Id).ToArray() });
                return matches.SingleOrDefault()?.Id;
            }
            async Task<bool> VerifyModuleBindings(string moduleSlotId, FluxResolvedModuleBindings bindings, CancellationToken cancellationToken)
            {
                // The SDK keeps its named I/O nodes directly below the module child.
                var module = await client.GetSlotAsync(moduleSlotId, 1, true, cancellationToken);
                return FluxSdkBindingInspector.Verify(module, bindings.InputMap, bindings.OutputMap);
            }
            var report = sub == "watch"
                ? await orchestrator.WatchAsync(manifestPath, parentId, uri, args.Option("library-path") ?? config.ResoniteManagedDataPath,
                    config.FluxDeployerPath, currentSession.UniqueSessionId,
                    TimeSpan.FromMilliseconds(args.IntOption("poll-ms", 500, 100, 10000)), resolvedBindings, ResolveModuleSlot, ct,
                    VerifyModuleBindings)
                : await orchestrator.DeployAsync(manifestPath, parentId, uri, args.Option("library-path") ?? config.ResoniteManagedDataPath,
                    config.FluxDeployerPath, currentSession.UniqueSessionId, resolvedBindings, ResolveModuleSlot, ct,
                    VerifyModuleBindings);
            if (!report.Success)
                throw new RLoopException("FLUX_MANIFEST_DEPLOY_FAILED", "One or more Flux modules failed; successful modules were checkpointed.", ExitCodes.ExternalToolFailed,
                    new Dictionary<string, object?> { ["report"] = report }, [report.Recovery]);
            output.Success(report, writer =>
            {
                foreach (var module in report.Modules) writer.WriteLine($"{module.Action,-7} {module.Name} build={module.BuildSucceeded} deploy={module.Deployed}");
                writer.WriteLine($"atomic={report.Atomic}; recovery={report.Recovery}");
            });
            return ExitCodes.Success;
        }
        FluxResult result;
        if (sub is "build" or "check" or "watch")
        {
            var request = new FluxBuildRequest(args.Positional(2, "ProtoGraph source"), args.Option("project"), args.Option("out"),
                args.Option("library-path") ?? config.ResoniteManagedDataPath, !args.Has("full-errors"));
            result = sub switch
            {
                "build" => await flux.BuildAsync(request, ct),
                "check" => await flux.CheckAsync(request, ct),
                _ => await flux.WatchAsync(request, ct)
            };
        }
        else if (sub == "deploy")
        {
            var uri = await ResolveConnectionUrlAsync(args, config, ct);
            var project = Path.GetFullPath(args.RequireOption("project"));
            var module = args.RequireOption("module");
            await using var client = new ResoniteLinkClientAdapter(TimeSpan.FromSeconds(config.TimeoutSeconds), ReflectionCacheFrom(args));
            await client.ConnectAsync(uri, TimeSpan.FromSeconds(config.TimeoutSeconds), ct);
            var parentId = await new WorldService(client, GeneratedContentMetadata.SourceForVersion(ProductVersion()))
                .ResolveSlotIdAsync(args.Option("parent") ?? "Root", ct);
            result = await flux.DeployAsync(new FluxDeployRequest(project, module, parentId, uri,
                args.Option("library-path") ?? config.ResoniteManagedDataPath, config.FluxDeployerPath), ct);
        }
        else throw UnknownCommand($"flux {sub}");

        if (!result.Success)
        {
            var diagnosticChannels = (result.Diagnostics ?? []).Select(diagnostic => diagnostic.Channel).Distinct().ToArray();
            throw new RLoopException("FLUX_COMMAND_FAILED", $"Flux-SDK {sub} failed with exit code {result.ExitCode}.", ExitCodes.ExternalToolFailed,
                new Dictionary<string, object?>
                {
                    ["exitCode"] = result.ExitCode, ["diagnostics"] = result.Diagnostics ?? [],
                    ["primaryDiagnostics"] = result.PrimaryDiagnostics ?? [],
                    ["diagnosticChannels"] = diagnosticChannels,
                    ["stdout"] = result.StandardOutput, ["stderr"] = result.StandardError
                },
                diagnosticChannels.Length == 0
                    ? ["Inspect error.context.stdout and error.context.stderr for raw Flux-SDK output."]
                    : [$"Fix primaryDiagnostics first; parsed diagnostics came from {string.Join(" and ", diagnosticChannels)}."]);
        }
        output.Success(result, w => { if (!string.IsNullOrWhiteSpace(result.StandardOutput)) w.Write(result.StandardOutput); if (!string.IsNullOrWhiteSpace(result.StandardError)) w.Write(result.StandardError); });
        return ExitCodes.Success;
    }

    private static int RunLogs(ParsedArguments args, OutputWriter output, RLoopConfig config)
    {
        var path = args.Option("path") ?? args.Option("log-path") ?? config.ResoniteLogPath;
        if (string.IsNullOrWhiteSpace(path))
            throw new RLoopException("RESONITE_LOG_PATH_MISSING", "No Resonite log path was configured.", ExitCodes.ConfigurationError,
                suggestions: ["Pass --path <log-file-or-directory> or set RESONITE_LOG_PATH."]);
        if (Directory.Exists(path))
            path = Directory.EnumerateFiles(path, "*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                   ?? throw new RLoopException("LOG_NOT_FOUND", $"No .log files were found in '{path}'.", ExitCodes.NotFound);
        if (!File.Exists(path)) throw new RLoopException("LOG_NOT_FOUND", $"Log file '{path}' was not found.", ExitCodes.NotFound);
        var tail = args.IntOption("tail", 200, 1, 10000);
        var lines = File.ReadLines(path).TakeLast(tail).ToArray();
        output.Success(new { path = Path.GetFullPath(path), lines }, w => { foreach (var line in lines) w.WriteLine(line); });
        return ExitCodes.Success;
    }

    private static IReadOnlyDictionary<string, string> ParseAssignments(IReadOnlyList<string> values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var assignment in values)
        {
            var equals = assignment.IndexOf('=');
            if (equals <= 0) throw new RLoopException("INVALID_ASSIGNMENT", $"Expected --set Member=value, got '{assignment}'.", ExitCodes.InvalidArguments);
            result[assignment[..equals]] = assignment[(equals + 1)..];
        }
        return result;
    }

    private static ReflectionCacheOptions ReflectionCacheFrom(ParsedArguments args)
    {
        var options = new ReflectionCacheOptions(args.Option("cache") ?? "auto", args.Option("cache-dir"));
        options.Validate();
        if (args.Has("refresh"))
        {
            if (options.Mode == "off") throw new RLoopException("INVALID_ARGUMENT", "--refresh cannot be combined with --cache off.", ExitCodes.InvalidArguments);
            options = options with { Mode = "refresh" };
        }
        return options;
    }

    private static ApplyOptions ApplyOptionsFrom(ParsedArguments args, OutputWriter output) => new(
        args.Option("state"), args.Has("adopt"), args.Has("profile"),
        args.Has("quiet") || args.Has("brief") && !args.Has("ndjson-progress") ? null : progress => output.Progress(progress, args.Has("ndjson-progress")),
        args.Has("prune"), args.Confirmed);

    private static string ProductVersion()
    {
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        var informational = typeof(Program).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .SingleOrDefault()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational) ? version : informational.Split('+')[0];
    }

    private static Vector3Value? ParseVector(ParsedArguments args, string name) => args.Option(name) is { } text ? Vector3Value.Parse(text, $"--{name}") : null;
    private static QuaternionValue? ParseQuaternion(ParsedArguments args, string name) => args.Option(name) is { } text ? QuaternionValue.Parse(text, $"--{name}") : null;
    private static void RequireYes(ParsedArguments args, string operation)
    {
        if (!args.Confirmed) throw new RLoopException("CONFIRMATION_REQUIRED", $"{operation} is destructive and requires --yes.", ExitCodes.ValidationFailed);
    }
    internal static RLoopException UnknownCommand(string command) => new("UNKNOWN_COMMAND", $"Unknown command '{command}'.", ExitCodes.InvalidArguments,
        suggestions: ["Run resoloop help to list commands."]);

    private static void PrintHelp(TextWriter writer, string? command = null)
    {
        var detail = command?.ToLowerInvariant() switch
        {
            "bundle" => """
resoloop bundle summary|tree|find|inspect|refs|extract|collect-dependencies BUNDLE [--json]

BUNDLE is an imported directory or manifest.json. All commands except collect-dependencies are offline.
summary: counts, observation times, dependency coverage; tree: --under SLOT_KEY --depth 3.
find: --name TEXT --type TYPE_SUBSTRING --text MEMBER_OR_VALUE --under SLOT_KEY.
inspect: --key KEY [--member LITERAL_NAME | --member-path JSON_ARRAY].
refs: --key KEY --direction in|out|both --depth 2 [--member NAME | --member-path JSON_ARRAY].
tree/find/inspect/refs: --offset 0 --limit 50 --max-bytes 65536 (item JSON byte budget).
Use nextOffset for continuation. Keys are exact; paths are name arrays, not unique selectors.
--dependencies FILE loads a supplemental capture; default is BUNDLE/dependencies.capture.json if present.
extract: --under SLOT_KEY --include-dependencies --depth 2 --max-objects 2000
         --max-bytes 16777216 --output NEW_FILE.json. Analysis excerpt, not an apply manifest.
collect-dependencies: --depth 3 --max-objects 2000 --max-bytes 16777216 --seconds 120
                      [--output NEW_FILE.json] [--url URL]. Requires the original world session.
Captures external Component/Slot fields only; no ownership expansion, Root/child traversal or asset download.
Read errors, opaque targets and limits stay explicit. Captures are sequential, not atomic.
""",
            "import" => """
resoloop import SLOT --output NEW_DIRECTORY [--max-slots 50000] [--split-slots 256] [--json]

Reads the exact subtree and Reflection; never mutates world content. Root itself is forbidden.
Writes manifest.json, immutable snapshot.json, state.json and report.json. Use a new directory for re-import.
--split-slots N stores an index plus hashed Slot groups in snapshot/*.json (0/default: single snapshot).
Edit existing.changes[COMPONENT_KEY][FIELD] or existing.referenceChanges[REFERENCE_KEY], then diff/apply manifest.json.
Use existing.slotChanges[SLOT_KEY][ATTRIBUTE] for Position/Rotation/Scale/IsActive/IsPersistent/Tag/OrderOffset.
existing.editFiles lists literal edit parts bound to the same ownershipKey and snapshotSha256; duplicate edits fail.
Reference targets use {kind,key,path?} or null; get keys/structured member paths from snapshot.references.
External dependencies remain unowned. Unsupported member writes stop; no recreation, pruning or automatic tagging.
World-session discovery must match the endpoint. Changed sessions/missing identities block edits.
""",
            "apply" => """
resoloop apply FILE.json [--state FILE] [--adopt] [--profile] [--ndjson-progress] [--prune --yes]

Validates and plans the complete document before mutation. State checkpoints make a failed non-atomic apply resumable.
--adopt binds one verified existing root. --prune deletes stale owned targets and always requires --yes.
""",
            "plan" or "diff" => """
resoloop plan|diff FILE.json [--state FILE] [--adopt]
  [--changes-only | --creates-only | --deletes-only | --summary]

Never changes the world. Without --brief, JSON includes a separate changes array; output filters affect only operations.
--brief emits one compact target/reason list (changes by default); --summary --brief emits counts only.
--report NEW_FILE.json saves the full standard JSON, including all changes. Existing files are never overwritten.
Review --deletes-only before apply --prune --yes.
""",
            "find" => """
resoloop find (--name TEXT [--exact] | --component TYPE) [--under SLOT] [--direct-children]
  [--exclude-reference-only] [--depth 8] [--json]
""",
            "inspect" => """
resoloop inspect SLOT|$slot:key [--state WORLD_STATE] [--depth 1] [--members] [--json]
resoloop inspect SLOT|$slot:key [--state WORLD_STATE] [--component TYPE] [--member NAME] [--components-only]
  [--exclude-reference-only] [--depth 1] [--json]

Component/member filters return a bounded flat component view with count and Slot paths.
Stable selectors are resolved to the current connection ID from --state.
""",
            _ => null
        };
        if (detail is not null) { writer.WriteLine(detail); return; }
        writer.WriteLine("""
resoloop - agent-first Resonite CLI loop

Project setup:
  resoloop --version [--json]
  resoloop init [DIRECTORY] [--json]
  resoloop schema list | schema describe document|node|slot|component|camera|test|assertion|probe|reflection|existing [--json]
  resoloop observe '$member:KEY.NAME' [...] --state WORLD_STATE [--json]
  resoloop type query --request FILE.json [--cache auto|off|refresh] [--cache-dir DIR] [--refresh] [--profile] [--json]
  resoloop type check --request FILE.json | --manifest FILE.json [--brief] [--profile] [--cache auto|off|refresh] [--json]
  Reflection cache options for connected commands: --cache auto|off|refresh --cache-dir DIR --refresh
  auto trusts matching endpoint/Resonite/ResoniteLink/CLI versions across restarts; no default expiry.
  resoloop manifest scaffold --output NEW_FILE.json [--key panel] [--json]
  resoloop manifest scaffold --kind provider --key KEY --type REFLECTED_TYPE --output NEW_NODE.json [--json]
  resoloop skills sync [DIRECTORY] (--check | --update) [--json]
  resoloop doctor [--url ws://localhost:PORT] [--project DIR] [--library-path DIR] [--json]
  resoloop plugin install SOURCE [--ref GIT_REF] [--project DIR] [--json]
  resoloop plugin list [--project DIR] [--json]
  resoloop plugin remove NAME --yes [--project DIR] [--json]   (also deletes the plugin's data/ directory)
  resoloop [--project DIR] PLUGIN_COMMAND [ARGUMENTS...]   (arguments after the command name go to the plugin unchanged)

Connection and observation:
  resoloop import SLOT --output NEW_DIRECTORY [--max-slots 50000] [--split-slots 256] [--json]
  resoloop bundle summary|tree|find|inspect|refs|extract|collect-dependencies BUNDLE (see help bundle)
  resoloop discover [--discovery-seconds 12] [--json]
  resoloop status|ping [--url ws://localhost:PORT] [--json]
  resoloop hierarchy [--under ID_OR_PATH_OR_STABLE --state FILE] [--depth 2] [--include-components] [--summary] [--json]
  resoloop find (--name TEXT [--exact] | --component TYPE) [--under SLOT] [--direct-children] [--depth 8] [--json]
  resoloop inspect SLOT|$slot:key [--state WORLD_STATE] [--depth 1] [--members] [--component TYPE] [--member NAME] [--components-only] [--json]
  resoloop scene summary FILE.json [--output summary.json]
  resoloop capture FILE.json --camera BOOKMARK [--output capture.jpg] [--width 1280 --height 720]
    [--screenshots-dir DIR] [--capture-timeout 60] (live .png/.jpg; offline .svg)
  resoloop capture FILE.json --frame SLOT|$slot:key --output capture.jpg [--state FILE]
    [--view front|rear] [--margin 1.1] [--fov 60] [--width 1280 --height 720] (live planar Canvas only)

Blender (offline; no installation or world mutation):
  resoloop blender find [--blender-executable PATH] [--json]
  resoloop blender run SCRIPT.py [--blend FILE.blend] [--arg=VALUE ...] [--json]
  resoloop blender export FILE.blend --output NEW_DIRECTORY --parent VERIFIED_SLOT [--name NAME] [--collection NAME] [--json]
    [--preserve-hierarchy] [--pack-pbr] [--legacy-root-providers]
    Export static meshes, textures, model.apply.json and report.json; review then validate/diff/apply.
    Providers use separate named Slots by default; legacy root layout is explicit for existing bundles.
    --preserve-hierarchy keeps local geometry/pivots; --pack-pbr packs direct Non-Color scalar maps.

Editing:
  resoloop slot create --name NAME [--parent SLOT] [--position x,y,z] [--rotation x,y,z,w] [--scale x,y,z]
  resoloop slot set SLOT [--name NAME] [--position x,y,z] [--rotation x,y,z,w] [--scale x,y,z]
  resoloop slot delete SLOT --yes
  resoloop component list SLOT
  resoloop component inspect COMPONENT_ID|$component:key [--state WORLD_STATE]
  resoloop component add SLOT TYPE [--set Member=value ...]
  resoloop component set COMPONENT_ID MEMBER VALUE
  resoloop component remove COMPONENT_ID --yes
  resoloop type search QUERY [--limit 50]
  resoloop type describe TYPE [--member FIELD] (field value type / enum values; Nullable is unwrapped)
  resoloop type specialize OPEN_GENERIC TYPE_ARGUMENT [...]
  resoloop validate FILE.json [--strict]
  resoloop plan|diff FILE.json [--state FILE] [--adopt] [--changes-only|--creates-only|--deletes-only|--summary]
  resoloop apply FILE.json [--state FILE] [--adopt] [--profile] [--ndjson-progress] [--prune --yes]
  resoloop test FILE.json [--state FILE] [--probe --yes]
  resoloop uix audit SLOT|$slot:key [--state FILE] [--depth 6] [--max-slots 256] [--strict]
  resoloop uix recipe list [--project DIR]
  resoloop uix recipe describe NAME [--project DIR]   (plugin recipes: PLUGIN:RECIPE)
  resoloop uix recipe export NAME --output NEW_FILE.json [--project DIR] (offline structural prototypes; no visual defaults)
  resoloop item audit SLOT [--strict] [--allow-external ID|PATH|$slot:key ...]
    [--allow-external-role COMPONENT_TYPE:MEMBER_PATH|COMPONENT_ID:MEMBER_PATH ...] [--state WORLD_STATE]
    Review externalRoleCandidates first; type roles cover all matching components, ID roles are session-scoped.
  resoloop tool audit SLOT|$slot:key [--state WORLD_STATE] [--depth 16]

ProtoFlux (Flux-SDK):
  resoloop flux status
  resoloop flux node search QUERY [--limit 50] [--refresh] [--library-path DIR]
  resoloop flux node describe NAME_OR_FULL_NAME [--library-path DIR]
  resoloop flux validate-manifest FILE.json [--resonite-version VERSION --flux-version VERSION]
  resoloop flux check|build|watch FILE.pg [--project DIR] [--out FILE] [--library-path DIR]
  resoloop flux deploy --project DIR --module MODULE_PATH [--parent SLOT] [--library-path DIR]
  resoloop flux deploy-manifest FILE.json [--parent SLOT|$slot:key] [--state WORLD_STATE]
  resoloop flux watch FILE.json [--parent SLOT|$slot:key] [--state WORLD_STATE] [--poll-ms 500]

Diagnostics:
  resoloop doctor
  resoloop logs [--path FILE_OR_DIRECTORY] [--tail 200]

Global options: --url, --timeout SECONDS, --command-timeout SECONDS, --json, --verbose
  --texture-transfer file|data: file (default) lets Resonite open texture paths itself; data decodes images here and
    sends their pixels, for a Resonite that cannot open this CLI's files (another host, or outside this container).
  --brief: compact diff/plan, validate, test and UIX audit; apply progress is suppressed unless --ndjson-progress.
  --report NEW_FILE.json: save full success/error JSON before projection; never overwrite existing files.
  Brief/report output is JSON even without --json. Unprojected commands retain their normal result data.
Discovery: --url auto [--session EXACT_SESSION_ID_OR_NAME] [--discovery-seconds 12] (1..60 seconds)
List announcements with discover; auto requires exactly one match. Explicit URLs keep their existing precedence.
Exact Slot path (PowerShell): 'path:["Root","A/B"," Label "]' preserves separators and spaces in names.
Configuration priority: CLI > environment > .resoloop.json > ~/.resoloop/config.json
Environment: RESONITE_LINK_URL, RESOLOOP_TIMEOUT_SECONDS, RESOLOOP_COMMAND_TIMEOUT_SECONDS, RESOLOOP_FLUX_EXECUTABLE, RESONITE_MANAGED_DATA_PATH, RESONITE_LOG_PATH, RESOLOOP_BLENDER_EXECUTABLE, RESOLOOP_TEXTURE_TRANSFER
""");
    }
}
