using System.Net.Sockets;
using System.Text.Json.Nodes;
using FileMCP.Core;

namespace FileMCP.Core.Tests;

internal static partial class Program
{
    private static async Task TestProjectsAsync(string root)
    {
        var store = new SettingsStore(Path.Combine(root, "project-settings"));
        var profiles = Path.Combine(root, "project-profiles");
        var capture = Directory.CreateDirectory(Path.Combine(root, "project-origins")).FullName;
        var firstRoot = Directory.CreateDirectory(Path.Combine(root, "project-0")).FullName;
        var legacy = new FileMcpSettings
        {
            TunnelId = "tunnel_" + Guid.NewGuid().ToString("N"),
            Profile = "legacy-" + Guid.NewGuid().ToString("N"),
            Port = FreePort(), AllowedDirectory = firstRoot, EnableCommands = true,
        };
        store.Save(legacy);
        await using var projects = new FileMcpProjects(store, profiles);
        var first = projects.Projects.Single();
        Assert(first.Definition.UsesLegacyCredential && first.Definition.Settings == legacy, "existing connection and preferences migrate to the first project");
        var second = projects.Add();
        Assert(!second.Definition.UsesLegacyCredential && second.Definition.Settings.Port == 0 && !second.Definition.Settings.EnableCommands,
            "new projects have scoped credentials, automatic ports, and opt-in shell");
        foreach (var duplicate in new[]
        {
            second.Definition.Settings with { TunnelId = legacy.TunnelId },
            second.Definition.Settings with { Profile = legacy.Profile },
            second.Definition.Settings with { Port = legacy.Port },
        })
        {
            try { projects.Save(second, second.Definition.Name, duplicate); throw new Exception("Duplicate project configuration was accepted"); }
            catch (FileMcpException ex) { Assert(ex.Message.Contains("already assigned", StringComparison.Ordinal), "project catalog rejects duplicate routing settings"); }
        }
        for (var index = projects.Projects.Count; index < 10; index++) projects.Add();
        var all = projects.Projects.ToArray();
        for (var index = 0; index < all.Length; index++)
        {
            var project = all[index];
            var sharedDirectory = Directory.CreateDirectory(Path.Combine(root, $"project-{index}")).FullName;
            File.WriteAllText(Path.Combine(sharedDirectory, "identity.txt"), $"project-{index}");
            var settings = project.Definition.Settings with { AllowedDirectory = sharedDirectory, EnableCommands = true };
            if (index > 0) settings = settings with { TunnelId = "tunnel_" + project.Definition.Id.ToString("N") };
            projects.Save(project, $"Project {index}", settings);
        }
        await using (var reopened = new FileMcpProjects(store, profiles))
        {
            Assert(reopened.Projects.Select(project => project.Definition).SequenceEqual(all.Select(project => project.Definition)),
                "project IDs, names, and settings survive reopening without repeating migration");
            projects.Save(first, "Migrated project", first.Definition.Settings);
            try { reopened.Add(); throw new Exception("A stale app instance overwrote the current project catalog"); }
            catch (FileMcpException ex) { Assert(ex.Message.Contains("changed in another FileMCP instance", StringComparison.Ordinal), "stale catalog updates cannot overwrite project changes"); }
        }

        var previousClient = Environment.GetEnvironmentVariable("MCP_TUNNEL_CLIENT");
        var previousCapture = Environment.GetEnvironmentVariable("MCP_TEST_PROJECT_CAPTURE_DIR");
        Environment.SetEnvironmentVariable("MCP_TUNNEL_CLIENT", SelfLauncher(root));
        Environment.SetEnvironmentVariable("MCP_TEST_PROJECT_CAPTURE_DIR", capture);
        try
        {
            await Task.WhenAll(all.Select(project => project.StartAsync("sk-test-project")));
            Assert(all.All(project => project.Runtime.State.Status == LocalMcpRuntimeStatus.Running), "ten project runtimes started together");
            var origins = all.Select(project =>
            {
                var lines = File.ReadAllLines(Path.Combine(capture, project.Definition.Settings.Profile));
                return (Port: new Uri(lines[0]).Port, Token: lines[1]);
            }).ToArray();
            Assert(origins.Select(origin => origin.Port).Distinct().Count() == all.Length && origins.All(origin => origin.Port > 0), "each tunnel received its own bound port");
            Assert(origins.Select(origin => origin.Token).Distinct().Count() == all.Length, "each tunnel received its own local credential");
            var wrongToken = await SendHttpAsync(origins[0].Port, "POST", "/mcp", AuthHeaders(origins[1].Token), "{}");
            Assert(wrongToken.StartsWith("HTTP/1.1 401", StringComparison.Ordinal), "another project's local token cannot access the server");

            var command = IsWindows
                ? "while (-not (Test-Path release)) { Start-Sleep -Milliseconds 50 }; Get-Content identity.txt"
                : "while [ ! -f release ]; do sleep 0.05; done; cat identity.txt";
            var sessions = await Task.WhenAll(origins.Select(origin => ProjectCallAsync(origin, "start_command",
                Obj(("request_id", "parallel"), ("command", command), ("timeout_seconds", 60)))));
            Assert(sessions.All(session => session["state"]!.GetValue<string>() == "running"), "all ten shell sessions are alive simultaneously");

            await first.Runtime.StopAsync();
            Assert(first.Runtime.State.Status == LocalMcpRuntimeStatus.Stopped && all.Skip(1).All(project => project.IsActive),
                "disconnecting a project leaves the other nine connected");
            try
            {
                await SendHttpAsync(origins[0].Port, "POST", "/mcp", AuthHeaders(origins[0].Token), "{}");
                throw new Exception("Disconnected project is still reachable");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                Assert(true, "stopped project releases its listener");
            }
            for (var index = 1; index < all.Length; index++)
                File.WriteAllText(Path.Combine(all[index].SharedDirectory, "release"), "");
            var completed = await Task.WhenAll(Enumerable.Range(1, all.Length - 1).Select(async index =>
            {
                var sessionId = sessions[index]["session_id"]!.GetValue<string>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    var result = await ProjectCallAsync(origins[index], "read_command_output", Obj(("session_id", sessionId)));
                    if (result["state"]!.GetValue<string>() != "running") return result;
                    await Task.Delay(50, timeout.Token);
                }
            }));
            for (var index = 0; index < completed.Length; index++)
                Assert(completed[index]["exit_code"]?.GetValue<int>() == 0 && completed[index]["output"]?.GetValue<string>().Trim() == $"project-{index + 1}",
                    "each command completed in its own project directory");

            projects.Save(first, first.Definition.Name, first.Definition.Settings with { EnableCommands = false, Port = 0 });
            await first.StartAsync("sk-test-project");
            var newOrigin = File.ReadAllLines(Path.Combine(capture, first.Definition.Settings.Profile));
            var newEndpoint = (new Uri(newOrigin[0]).Port, newOrigin[1]);
            var context = await ProjectCallAsync(newEndpoint, "workspace_context", new JsonObject());
            Assert(context["shell_commands_enabled"]?.GetValue<bool>() == false, "a project can reconnect with shell disabled");
            await AssertThrowsAsync(() => ProjectCallAsync(newEndpoint, "run_command", Obj(("command", command))), "Unknown tool", "cached shell calls are rejected on that project");
            await projects.ShutdownAsync();
            Assert(all.All(project => project.Runtime.State.Status == LocalMcpRuntimeStatus.Stopped), "exiting the project manager stops every runtime");
            await projects.RemoveAsync(second);
            Assert(store.LoadProjects().Length == 9 && Directory.Exists(second.SharedDirectory), "removing a project retains its workspace files");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCP_TUNNEL_CLIENT", previousClient);
            Environment.SetEnvironmentVariable("MCP_TEST_PROJECT_CAPTURE_DIR", previousCapture);
        }
        Console.WriteLine($"{Platform}-projects: ok (10 simultaneous shell sessions)");
    }

    private static async Task<JsonNode> ProjectCallAsync((int Port, string Token) origin, string name, JsonObject arguments)
    {
        var request = Obj(("jsonrpc", "2.0"), ("id", 1), ("method", "tools/call"), ("params", Obj(("name", name), ("arguments", arguments))));
        var response = await SendHttpAsync(origin.Port, "POST", "/mcp", AuthHeaders(origin.Token), request.ToJsonString());
        var json = JsonNode.Parse(HttpBody(response))!;
        return json["result"]?["structuredContent"] ?? throw new FileMcpException(json["error"]?["message"]?.GetValue<string>() ?? HttpBody(response));
    }
}
