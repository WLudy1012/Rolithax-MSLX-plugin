extern alias SchemaWorker;

using System.Diagnostics;
using System.Text.Json;
using Rolithax.Schema.HostTasks;
using SchemaWorker::Rolithax.Schema.Worker;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>一键部署依赖的内嵌 Worker 归档与兼容模式配置。</summary>
public sealed class WorkerDeploymentTests
{
    [Fact]
    public void Plugin_embeds_worker_archives_for_supported_platforms()
    {
        var names = typeof(WorkerDeployment).Assembly.GetManifestResourceNames();
        foreach (var runtime in new[] { "win-x64", "linux-x64", "osx-arm64", "osx-x64" })
        {
            Assert.Contains(names, name => name.EndsWith($"Rolithax.Schema.Worker-{runtime}.zip", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Embedded_worker_archive_extracts_expected_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rolithax-worker-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            WorkerDeployment.ExtractForTest("win-x64", directory);
            foreach (var file in new[]
                     {
                         "Rolithax.Schema.Worker.exe",
                         "Rolithax.Schema.Worker.dll",
                         "Rolithax.Schema.Worker.deps.json",
                         "Rolithax.Schema.Worker.runtimeconfig.json",
                     })
            {
                Assert.True(File.Exists(Path.Combine(directory, file)), file);
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Empty_task_list_is_allowed_for_one_click_deployment()
    {
        var selected = Program.SelectHostTasks(Array.Empty<Preset>(), "windows");
        Assert.Empty(selected);
        var config = new WorkerConfig("secret", "exe", "work", selected, AllowSameAccount: true);
        Assert.True(config.AllowSameAccount);
    }

    [Fact]
    public void Generated_worker_config_parses_with_worker_serializer()
    {
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-config-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        try
        {
            var secret = Convert.ToBase64String(new byte[32]);
            var json = WorkerDeployment.BuildWorkerConfigJson(secret);
            var config = JsonSerializer.Deserialize<WorkerConfig>(json, WorkerProtocol.Json);
            Assert.NotNull(config);
            Assert.Equal(secret, config!.Secret);
            Assert.True(config.AllowSameAccount);
            Assert.Empty(config.Tasks);
            Assert.True(Path.IsPathFullyQualified(config.ExecutableDirectory));
            Assert.True(Path.IsPathFullyQualified(config.WorkDirectory));
            if (OperatingSystem.IsWindows()) Assert.False(string.IsNullOrWhiteSpace(config.DaemonSid));
            else Assert.NotNull(config.SocketPath);
        }
        finally
        {
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Redeploy_preserves_existing_worker_tasks()
    {
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-tasks-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "worker-config.json"),
                """
                {"secret":"old-secret","executableDirectory":"C:\\worker\\executables","workDirectory":"C:\\worker\\work","tasks":[{"id":"check-runtime","title":"查询运行时版本","description":"返回管理员配置的运行时版本。","program":"runtime-version.exe","arguments":["--version"],"users":["user-1"],"instances":[1],"timeoutSeconds":5}],"allowSameAccount":true}
                """);
            var tasks = WorkerDeployment.ReadExistingTasks();
            Assert.NotNull(tasks);
            var json = WorkerDeployment.BuildWorkerConfigJson(Convert.ToBase64String(new byte[32]), tasks);
            var config = JsonSerializer.Deserialize<WorkerConfig>(json, WorkerProtocol.Json);
            Assert.NotNull(config);
            var task = Assert.Single(config!.Tasks);
            Assert.Equal("check-runtime", task.Id);
            Assert.Equal("runtime-version.exe", task.Program);
        }
        finally
        {
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Invalid_existing_worker_config_is_not_treated_as_empty()
    {
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-bad-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "worker-config.json"), "{\"tasks\":{}}");
            Assert.Throws<InvalidDataException>(() => WorkerDeployment.ReadExistingTasks());
        }
        finally
        {
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Stop_does_not_kill_an_unrelated_process_with_a_stale_marker_pid()
    {
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-pid-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 30 127.0.0.1")
            : new ProcessStartInfo("sleep", "30");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var child = Process.Start(start)!;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "worker.json"),
                $$"""{"version":"1.0.0","runtime":"win-x64","pid":{{child.Id}},"startedAt":0,"sameAccount":true}""");
            var deployment = new WorkerDeployment();

            var stopped = deployment.Stop();

            Assert.True(stopped.Ok, stopped.Message);
            Assert.False(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Deploy_starts_and_stops_worker()
    {
        if (Environment.GetEnvironmentVariable("ROLITHAX_WORKER_DEPLOY_TEST") != "1") return;
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-deploy-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        var deployment = new WorkerDeployment();
        try
        {
            var (ok, message, status) = deployment.Deploy();
            Assert.True(ok, message);
            Assert.True(status.Running, message);
            var stopped = deployment.Stop();
            Assert.True(stopped.Ok, stopped.Message);
            Assert.False(deployment.GetStatus().Running);
        }
        finally
        {
            deployment.Stop();
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EnsureStarted_redeploys_worker_when_plugin_version_changes()
    {
        if (Environment.GetEnvironmentVariable("ROLITHAX_WORKER_DEPLOY_TEST") != "1") return;
        TestHost.Reset();
        var root = Path.Combine(Path.GetTempPath(), "rolithax-worker-upgrade-" + Guid.NewGuid().ToString("N"));
        WorkerDeployment.RootOverride = root;
        var deployment = new WorkerDeployment();
        try
        {
            var (ok, message, _) = deployment.Deploy();
            Assert.True(ok, message);
            Assert.True(deployment.Stop().Ok);

            var markerPath = Path.Combine(root, "worker.json");
            var marker = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(markerPath))!.AsObject();
            marker["version"] = "0.0.1";
            File.WriteAllText(markerPath, marker.ToJsonString());

            deployment.EnsureStarted();

            var status = deployment.GetStatus();
            Assert.True(status.Running, status.Message);
            Assert.Equal(Rolithax.Plugin.DaemonExtensions.RolithaxPlugin.AssemblyVersion, status.Version);
        }
        finally
        {
            deployment.Stop();
            WorkerDeployment.RootOverride = null;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
