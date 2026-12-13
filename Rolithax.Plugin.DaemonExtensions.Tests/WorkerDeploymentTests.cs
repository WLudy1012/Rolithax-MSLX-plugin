extern alias SchemaWorker;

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
}
