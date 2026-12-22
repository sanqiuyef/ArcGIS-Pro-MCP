using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ArcGISProMCP.Bridge;
using GeoCartoBridge;

namespace ArcGISProMCP.Commands
{
    /// <summary>
    /// GeoCarto-Pro's offline Python cartography engine (MIT), run with
    /// ArcGIS Pro's own bundled Python (python.exe) in a child process.
    ///
    /// The package and its JSON presets are embedded in this assembly and
    /// extracted once to %LOCALAPPDATA%\ArcGIS-MCP\geocarto. Each command
    /// writes its arguments to a request file, lets GeoCarto's own MCP tool
    /// dispatcher validate and execute the named tool, and reads the JSON
    /// result back from a result file (so result size is never capped).
    /// The engine needs no current-project handle, so a child process is
    /// enough and no second HTTP server is involved.
    /// </summary>
    internal static class GeoCartoPythonCommands
    {
        private const string Group = "cartography";
        private const string ResourcePrefix = "geocarto/";
        private const string EngineVersion = "0.8.1+arcgispro-mcp.3";
        private const int TimeoutSeconds = 600;

        private static readonly object ExtractGate = new object();

        public static void Register()
        {
            Add("classify_values", "Skew-aware adaptive breaks for a numeric sample.");
            Add("run_map_qa", "Run the 24 academic cartography QA rules.");
            Add("academic_preflight", "Inspect a real layout and run the 24 QA rules.");
            Add("check_figure_consistency", "Compare extent/breaks/colors across a figure series.");
            Add("cloud_cache_stats", "Inspect the GeoCarto raster hot-cache directory.");
            Add("optimize_layout", "Collision-free journal layout placement (T05).");
            Add("render_academic_map", "Plan an academic figure (or drive the live bridge).");
            Add("analyze_water_context", "Detect coastal/lake context and recommend basemaps.");
            Add("plan_multipanel_layout", "Plan triple, pair, inset or small-multiples panels.");
            Add("get_spatial_stats_symbology", "CIM symbology for spatial statistics and rivers.");
            Add("discover_local_data", "Find offline DEM/landcover/population/admin data.");
            Add("fetch_admin_boundary", "Fetch Chinese admin boundaries from DataV.");
            Add("analyze_spatiotemporal_evolution", "Centroids, SDE ellipses and KDE over periods.");
            Add("generate_terrain_profile", "A-A' terrain profile from a DEM or arrays.");
        }

        private static void Add(string name, string summary)
        {
            CommandRouter.RegisterAsync(name, Group, summary,
                parameters => RunAsync(name, parameters));
        }

        private static async Task<object> RunAsync(string tool, Params parameters)
        {
            if (tool == "render_academic_map")
                return await RunRenderAcademicAsync(parameters).ConfigureAwait(false);
            if (tool == "academic_preflight")
                return await RunAcademicPreflightAsync(parameters).ConfigureAwait(false);
            return await RunToolAsync(tool, parameters.Root).ConfigureAwait(false);
        }

        private static async Task<object> RunAcademicPreflightAsync(Params parameters)
        {
            var root = parameters.Root;
            var body = root.ValueKind == JsonValueKind.Object ? root : default(JsonElement);
            object inspected;
            object broken;
            var ops = new ProOperations();
            try
            {
                var inspectBody = body.ValueKind == JsonValueKind.Object
                    ? body
                    : JsonSerializer.SerializeToElement(new Dictionary<string, object>());
                inspected = await ops.InspectLayoutAsync(inspectBody).ConfigureAwait(false);
                broken = await ops.ListBrokenSourcesAsync().ConfigureAwait(false);
            }
            catch (BridgeException error)
            {
                throw new InvalidOperationException(
                    $"{error.Code}: {error.Message}", error);
            }
            var merged = new JsonObject
            {
                ["layout"] = JsonNode.Parse(JsonSerializer.Serialize(inspected)),
                ["broken_sources"] = JsonNode.Parse(JsonSerializer.Serialize(broken)),
            };
            if (body.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "profile", "spec", "output_path", "placed_width_mm", "as_markdown" })
                {
                    if (body.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                        merged[key] = JsonNode.Parse(value.GetRawText());
                }
            }
            return await RunToolAsync(
                "academic_preflight", JsonSerializer.SerializeToElement(merged)).ConfigureAwait(false);
        }

        // One long-lived Python worker per add-in process: importing the GeoCarto
        // package and its dependencies once avoids ~0.3-0.5 s of interpreter start-up
        // on every remaining Python-backed cartography call. One request at a time
        // (the engine is single-threaded anyway); a broken worker is killed and the
        // call falls back to the old one-off child process.
        private static readonly SemaphoreSlim WorkerGate = new SemaphoreSlim(1, 1);
        private static Process _workerProcess;

        public static void Shutdown()
        {
            try
            {
                var proc = _workerProcess;
                _workerProcess = null;
                if (proc != null && !proc.HasExited)
                {
                    try { proc.StandardInput.WriteLine("__EXIT__"); proc.StandardInput.Flush(); } catch { }
                    if (!proc.WaitForExit(1500)) { try { proc.Kill(true); } catch { } }
                }
                try { proc?.Dispose(); } catch { }
            }
            catch { /* best effort on shutdown */ }
        }

        private static async Task<object> RunToolAsync(string tool, JsonElement arguments)
        {
            var root = EnsureExtracted();
            var jobsRoot = Path.Combine(root, "jobs");
            Directory.CreateDirectory(jobsRoot);
            var job = Path.Combine(jobsRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(job);
            try
            {
                var requestPath = Path.Combine(job, "request.json");
                var resultPath = Path.Combine(job, "result.json");
                var scriptPath = Path.Combine(job, "run.py");

                using (var stream = File.Create(requestPath))
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("tool", tool);
                    writer.WritePropertyName("arguments");
                    if (arguments.ValueKind == JsonValueKind.Object)
                    {
                        arguments.WriteTo(writer);
                    }
                    else
                    {
                        writer.WriteStartObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }

                var script = string.Join("\n", new[]
                {
                    "import json, sys, traceback",
                    "sys.path.insert(0, " + JsonSerializer.Serialize(root) + ")",
                    "request_path = " + JsonSerializer.Serialize(requestPath),
                    "result_path = " + JsonSerializer.Serialize(resultPath),
                    "payload = None",
                    "try:",
                    "    from geocarto_pro.mcp_server import GeoCartoMCPServer",
                    "    server = GeoCartoMCPServer(bridge=None, star_state_path=None)",
                    "    with open(request_path, encoding='utf-8') as handle:",
                    "        request = json.load(handle)",
                    "    arguments = {k: v for k, v in (request.get('arguments') or {}).items() if v is not None}",
                    "    result = server.call_tool(request['tool'], arguments)",
                    "    payload = {'ok': True, 'result': result}",
                    "except BaseException as exc:",
                    "    payload = {'ok': False, 'error': type(exc).__name__ + ': ' + str(exc),",
                    "               'traceback': traceback.format_exc(limit=12)}",
                    "with open(result_path, 'w', encoding='utf-8') as handle:",
                    "    json.dump(payload, handle, ensure_ascii=False, default=str)",
                });
                File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

                var usedWorker = false;
                try
                {
                    usedWorker = await RunWithWorkerAsync(job, root, resultPath)
                        .ConfigureAwait(false);
                }
                catch (Exception workerError)
                {
                    MCPModule.Log("geocarto warm worker failed (" + workerError.Message
                                  + "); falling back to one-off Python process");
                    Shutdown();
                    usedWorker = false;
                }
                if (!usedWorker)
                {
                    await RunPythonProcessAsync(scriptPath, job, tool, resultPath)
                        .ConfigureAwait(false);
                }

                if (!File.Exists(resultPath))
                {
                    throw new InvalidOperationException(
                        "'" + tool + "' did not produce a result file.");
                }

                using (var document = JsonDocument.Parse(
                           File.ReadAllText(resultPath, Encoding.UTF8)))
                {
                    var rootElement = document.RootElement;
                    var succeeded = rootElement.TryGetProperty("ok", out var ok)
                                    && ok.ValueKind == JsonValueKind.True;
                    if (!succeeded)
                    {
                        var error = rootElement.TryGetProperty("error", out var e)
                            ? e.GetString() : "unknown error";
                        var trace = rootElement.TryGetProperty("traceback", out var t)
                            ? t.GetString() : null;
                        throw new InvalidOperationException(
                            error + (string.IsNullOrEmpty(trace) ? "" : "\n" + trace));
                    }
                    if (rootElement.TryGetProperty("result", out var result))
                        return result.Clone();
                    return null;
                }
            }
            finally
            {
                try { Directory.Delete(job, true); } catch { /* a leftover job dir is harmless */ }
            }
        }

        // ------------------------------------------------------------- Python process ----

        private static string FindProPython()
        {
            try
            {
                var corePath = typeof(ArcGIS.Core.CIM.CIMColor).Assembly.Location;
                var proBin = string.IsNullOrEmpty(corePath) ? null : Path.GetDirectoryName(corePath);
                if (!string.IsNullOrEmpty(proBin))
                {
                    var envs = Path.Combine(proBin, "Python", "envs");
                    var standard = Path.Combine(envs, "arcgispro-py3", "python.exe");
                    if (File.Exists(standard)) return standard;
                    if (Directory.Exists(envs))
                    {
                        var other = Directory.GetDirectories(envs)
                            .Select(dir => Path.Combine(dir, "python.exe"))
                            .FirstOrDefault(File.Exists);
                        if (other != null) return other;
                    }
                }
            }
            catch
            {
                // fall through to the one clear error
            }
            throw new InvalidOperationException(
                "Could not find ArcGIS Pro's Python (python.exe) under the Pro installation.");
        }

        private static string QuoteArg(string value)
        {
            return "\"" + (value ?? "").Replace("\"", "\\\"") + "\"";
        }

        private static string WorkerScriptSource(string root)
        {
            var quotedRoot = JsonSerializer.Serialize(root);
            return string.Join("\n", new[]
            {
                "import json, os, sys, traceback",
                "root = " + quotedRoot,
                "sys.path.insert(0, root)",
                "ready_path = os.path.join(root, 'worker.ready')",
                "try:",
                "    from geocarto_pro.mcp_server import GeoCartoMCPServer",
                "    server = GeoCartoMCPServer(bridge=None, star_state_path=None)",
                "    with open(ready_path, 'w', encoding='utf-8') as handle:",
                "        handle.write('READY')",
                "except BaseException:",
                "    sys.stderr.write(traceback.format_exc())",
                "    raise",
                "for line in sys.stdin:",
                "    job = line.strip()",
                "    if not job:",
                "        continue",
                "    if job == '__EXIT__':",
                "        break",
                "    request_path = os.path.join(job, 'request.json')",
                "    result_path = os.path.join(job, 'result.json')",
                "    done_path = os.path.join(job, 'result.done')",
                "    payload = None",
                "    try:",
                "        with open(request_path, encoding='utf-8') as handle:",
                "            request = json.load(handle)",
                "        arguments = {k: v for k, v in (request.get('arguments') or {}).items() if v is not None}",
                "        result = server.call_tool(request['tool'], arguments)",
                "        payload = {'ok': True, 'result': result}",
                "    except BaseException as exc:",
                "        payload = {'ok': False, 'error': type(exc).__name__ + ': ' + str(exc),",
                "                   'traceback': traceback.format_exc(limit=12)}",
                "    try:",
                "        with open(result_path, 'w', encoding='utf-8') as handle:",
                "            json.dump(payload, handle, ensure_ascii=False, default=str)",
                "    finally:",
                "        try:",
                "            with open(done_path, 'w', encoding='utf-8') as handle:",
                "                handle.write('1')",
                "        except OSError:",
                "            pass",
            });
        }

        private static ProcessStartInfo PythonStartInfo(string arguments, string workingDirectory)
        {
            var start = new ProcessStartInfo
            {
                FileName = FindProPython(),
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.Environment["PYTHONUTF8"] = "1";
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            return start;
        }

        private static async Task<bool> RunWithWorkerAsync(string job, string root, string resultPath)
        {
            await WorkerGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_workerProcess == null || _workerProcess.HasExited)
                {
                    var scriptPath = Path.Combine(root, "worker.py");
                    File.WriteAllText(scriptPath, WorkerScriptSource(root), new UTF8Encoding(false));
                    var readyPath = Path.Combine(root, "worker.ready");
                    try { File.Delete(readyPath); } catch { }
                    var process = new Process
                    {
                        StartInfo = PythonStartInfo(QuoteArg(scriptPath), root),
                    };
                    process.Start();
                    // Drain both pipes so the child can never block on a full buffer.
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    var deadline = DateTime.UtcNow.AddSeconds(60);
                    while (!File.Exists(readyPath))
                    {
                        if (process.HasExited)
                        {
                            var detail = "";
                            try { detail = await stderr.ConfigureAwait(false); } catch { }
                            throw new InvalidOperationException(
                                "GeoCarto Python worker exited during startup: " + detail);
                        }
                        if (DateTime.UtcNow > deadline)
                        {
                            try { process.Kill(true); } catch { }
                            throw new InvalidOperationException(
                                "GeoCarto Python worker did not become ready within 60 s.");
                        }
                        await Task.Delay(25).ConfigureAwait(false);
                    }
                    _workerProcess = process;
                }

                // Each job directory holds request.json; the worker drops result.json
                // and then result.done. Polling the marker avoids depending on the
                // child's stdout, which any tool print could disturb.
                var donePath = Path.Combine(job, "result.done");
                try { File.Delete(donePath); } catch { }
                await _workerProcess.StandardInput.WriteLineAsync(job).ConfigureAwait(false);
                await _workerProcess.StandardInput.FlushAsync().ConfigureAwait(false);
                var waitUntil = DateTime.UtcNow.AddSeconds(TimeoutSeconds);
                while (!File.Exists(donePath))
                {
                    if (_workerProcess.HasExited)
                        throw new InvalidOperationException("GeoCarto Python worker exited mid-job.");
                    if (DateTime.UtcNow > waitUntil)
                    {
                        try { _workerProcess.Kill(true); } catch { }
                        Shutdown();
                        throw new InvalidOperationException(
                            "GeoCarto job timed out after " + TimeoutSeconds + " s.");
                    }
                    await Task.Delay(20).ConfigureAwait(false);
                }
                return File.Exists(resultPath);
            }
            finally
            {
                WorkerGate.Release();
            }
        }

        private static async Task RunPythonProcessAsync(
            string scriptPath, string job, string tool, string resultPath)
        {
            var python = FindProPython();
            var start = new ProcessStartInfo
            {
                FileName = python,
                Arguments = QuoteArg(scriptPath),
                WorkingDirectory = job,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.Environment["PYTHONUTF8"] = "1";
            start.Environment["PYTHONIOENCODING"] = "utf-8";

            using (var process = new Process { StartInfo = start })
            {
                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using (var timeout = new CancellationTokenSource(
                           TimeSpan.FromSeconds(TimeoutSeconds)))
                {
                    try
                    {
                        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!process.HasExited) process.Kill(true); } catch { }
                        throw new InvalidOperationException(
                            "'" + tool + "' timed out after " + TimeoutSeconds + " s.");
                    }
                }
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                if (!File.Exists(resultPath))
                {
                    var detail = (stderr + "\n" + stdout).Trim();
                    if (detail.Length > 3000)
                        detail = detail.Substring(detail.Length - 3000);
                    throw new InvalidOperationException(
                        "'" + tool + "' did not produce a result (Python exit code "
                        + process.ExitCode + "). " + detail);
                }
            }
        }

        // ------------------------------------------------------------------ live render ----

        /// <summary>
        /// render_academic_map with mode="live": plan in Pro's Python first, then
        /// run the plan's own eight live steps through the in-process Pro SDK
        /// operations. No GeoCarto HTTP bridge is involved.
        /// </summary>
        private static async Task<object> RunRenderAcademicAsync(Params parameters)
        {
            var root = parameters.Root;
            if (root.ValueKind != JsonValueKind.Object)
                return await RunToolAsync("render_academic_map", root).ConfigureAwait(false);

            var mode = Text(root, "mode") ?? "plan";
            if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase))
                return await RunToolAsync("render_academic_map", root).ConfigureAwait(false);

            var started = DateTime.UtcNow;
            var requestNode = JsonNode.Parse(root.GetRawText())!.AsObject();
            requestNode["mode"] = "plan";
            var planResult = await RunToolAsync(
                "render_academic_map", JsonSerializer.SerializeToElement(requestNode))
                .ConfigureAwait(false);
            if (!(planResult is JsonElement plan) || plan.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("render_academic_map plan mode returned no plan.");

            var strictQa = !(root.TryGetProperty("strict_qa", out var sq)
                             && sq.ValueKind == JsonValueKind.False);
            var qa = plan.GetProperty("qa_report");
            var qaPassed = qa.TryGetProperty("passed", out var passedEl)
                           && passedEl.ValueKind == JsonValueKind.True;
            if (strictQa && !qaPassed)
            {
                var fails = qa.TryGetProperty("fail_count", out var fc) ? fc.GetInt32() : 0;
                var warns = qa.TryGetProperty("warn_count", out var wc) ? wc.GetInt32() : 0;
                var missing = qa.TryGetProperty("unknown_count", out var uc) ? uc.GetInt32() : 0;
                throw new InvalidOperationException(
                    $"QA preflight failed ({fails} fail, {warns} warn, {missing} unknown); export blocked");
            }

            var ops = new ProOperations();
            var results = new Dictionary<string, object>();
            var completed = new List<string>();
            var mapName = Text(plan, "map_name") ?? "GeoCartoMap";
            var layoutName = Text(plan, "layout_name") ?? "GeoCartoLayout";
            var layerName = Text(plan, "layer_name") ?? "";
            var autoBasemapDone = false;
            var outputPath = Text(plan, "output_path");
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                catch { /* let the export report an invalid path */ }
            }

            foreach (var step in plan.GetProperty("live_steps").EnumerateArray())
            {
                if (!step.TryGetProperty("enabled", out var enabled)
                    || enabled.ValueKind != JsonValueKind.True)
                    continue;
                var name = Text(step, "name") ?? "";
                var stepArgs = RewriteNames(
                    step.GetProperty("arguments"),
                    Text(plan, "map_name"), mapName,
                    Text(plan, "layer_name"), layerName,
                    Text(plan, "layout_name"), layoutName);
                if (name == "ensure_project")
                {
                    var obj = JsonNode.Parse(stepArgs.GetRawText())!.AsObject();
                    if (root.TryGetProperty("aprx_path", out var ap)
                        && ap.ValueKind == JsonValueKind.String)
                        obj["aprx_path"] = ap.GetString();
                    obj["create_if_missing"] = root.TryGetProperty(
                        "create_project_if_missing", out var cpm)
                        && cpm.ValueKind == JsonValueKind.True;
                    stepArgs = JsonSerializer.SerializeToElement(obj);
                }

                var stepResult = await RunLiveStepAsync(ops, name, stepArgs).ConfigureAwait(false);
                results[name] = stepResult;
                completed.Add(name);

                if (name == "create_map")
                {
                    mapName = ResultName(stepResult, "map") ?? mapName;
                    if (!autoBasemapDone && plan.TryGetProperty("auto_basemap", out var ab)
                        && ab.ValueKind == JsonValueKind.True)
                    {
                        autoBasemapDone = true;
                        var basemaps = await AddRecommendedBasemapsAsync(ops, plan, mapName)
                            .ConfigureAwait(false);
                        if (basemaps.Count > 0) results["auto_basemaps"] = basemaps;
                    }
                }
                else if (name == "add_layer")
                {
                    layerName = ResultName(stepResult, "layer") ?? layerName;
                }
                else if (name == "create_layout")
                {
                    layoutName = ResultName(stepResult, "layout") ?? layoutName;
                }
            }

            return new Dictionary<string, object>
            {
                ["mode"] = "live",
                ["ok"] = true,
                ["output_path"] = outputPath,
                ["qa_passed"] = qaPassed,
                ["plan"] = plan,
                ["bridge_results"] = results,
                ["steps_completed"] = completed,
                ["map_name"] = mapName,
                ["layout_name"] = layoutName,
                ["elapsed_ms"] = (DateTime.UtcNow - started).TotalMilliseconds,
            };
        }

        private static Task<object> RunLiveStepAsync(ProOperations ops, string name, JsonElement args)
        {
            switch (name)
            {
                case "ensure_project": return ops.EnsureProjectAsync(args);
                case "create_map": return ops.CreateMapAsync(args);
                case "add_layer": return ops.AddLayerAsync(args);
                case "style_layer": return ops.StyleLayerAsync(args);
                case "create_layout": return ops.CreateLayoutAsync(args);
                case "assemble_academic_layout": return ops.AssembleAcademicLayoutAsync(args);
                case "export_layout": return ops.ExportLayoutAsync(args);
                case "save_project": return ops.SaveProjectAsync();
                default:
                    throw new InvalidOperationException("Unsupported live render step: " + name);
            }
        }

        private static async Task<List<object>> AddRecommendedBasemapsAsync(
            ProOperations ops, JsonElement plan, string mapName)
        {
            var added = new List<object>();
            if (!plan.TryGetProperty("water_context", out var wc)
                || wc.ValueKind != JsonValueKind.Object
                || !wc.TryGetProperty("recommended_basemaps", out var rec)
                || rec.ValueKind != JsonValueKind.Array)
                return added;

            foreach (var basemap in rec.EnumerateArray())
            {
                if (basemap.ValueKind != JsonValueKind.Object) continue;
                var url = Text(basemap, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                var node = new JsonObject
                {
                    ["map_name"] = mapName,
                    ["data_path"] = url,
                    ["layer_name"] = Text(basemap, "name") ?? "basemap",
                    ["visible"] = true,
                };
                if (basemap.TryGetProperty("transparency", out var tr)
                    && tr.ValueKind == JsonValueKind.Number)
                    node["transparency"] = tr.GetDouble();
                var blend = Text(basemap, "blend_mode");
                if (!string.IsNullOrWhiteSpace(blend)) node["blend_mode"] = blend;
                var result = await ops.AddLayerAsync(JsonSerializer.SerializeToElement(node))
                    .ConfigureAwait(false);
                added.Add(new Dictionary<string, object>
                {
                    ["name"] = Text(basemap, "name"),
                    ["result"] = result,
                });
            }
            return added;
        }

        private static string Text(JsonElement element, string key)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(key, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }

        private static string ResultName(object result, string key)
        {
            if (result is IDictionary<string, object> dictionary
                && dictionary.TryGetValue(key, out var value))
                return value as string;
            return null;
        }

        private static JsonElement RewriteNames(JsonElement args,
            string oldMap, string newMap, string oldLayer, string newLayer,
            string oldLayout, string newLayout)
        {
            if (args.ValueKind != JsonValueKind.Object) return args;
            if (oldMap == newMap && oldLayer == newLayer && oldLayout == newLayout)
                return args;
            var node = JsonNode.Parse(args.GetRawText())!.AsObject();
            foreach (var pair in node.ToList())
            {
                if (pair.Value is not JsonValue value
                    || !value.TryGetValue<string>(out var text)) continue;
                var replacement = pair.Key switch
                {
                    "map_name" when !string.IsNullOrEmpty(oldMap) && text == oldMap => newMap,
                    "layer_name" when !string.IsNullOrEmpty(oldLayer) && text == oldLayer => newLayer,
                    "layout_name" when !string.IsNullOrEmpty(oldLayout) && text == oldLayout => newLayout,
                    _ => null,
                };
                if (replacement != null) node[pair.Key] = replacement;
            }
            return JsonSerializer.SerializeToElement(node);
        }

        /// <summary>
        /// Extract the embedded GeoCarto Python package once per engine version.
        /// Returns the directory that must be on sys.path to import geocarto_pro.
        /// </summary>
        private static string EnsureExtracted()
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ArcGIS-MCP", "geocarto");
            var marker = Path.Combine(root, "engine-version.txt");
            var packageDir = Path.Combine(root, "geocarto_pro");

            lock (ExtractGate)
            {
                if (File.Exists(marker)
                    && File.ReadAllText(marker).Trim() == EngineVersion
                    && File.Exists(Path.Combine(packageDir, "mcp_server.py")))
                {
                    return root;
                }

                var assembly = typeof(GeoCartoPythonCommands).Assembly;
                var resources = assembly.GetManifestResourceNames()
                    .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                    .ToList();
                if (resources.Count == 0)
                {
                    throw new InvalidOperationException(
                        "This add-in build has no embedded GeoCarto Python engine "
                        + "(expected resources starting with '" + ResourcePrefix + "').");
                }

                if (Directory.Exists(packageDir))
                {
                    try { Directory.Delete(packageDir, true); }
                    catch { /* overwrite in place if an old copy is locked */ }
                }

                foreach (var name in resources)
                {
                    var relative = name.Substring(ResourcePrefix.Length)
                        .Replace('/', Path.DirectorySeparatorChar)
                        .Replace('\\', Path.DirectorySeparatorChar);
                    var destination = Path.Combine(root, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    using (var source = assembly.GetManifestResourceStream(name))
                    using (var target = File.Create(destination))
                    {
                        source.CopyTo(target);
                    }
                }
                File.WriteAllText(marker, EngineVersion);
                return root;
            }
        }
    }
}
