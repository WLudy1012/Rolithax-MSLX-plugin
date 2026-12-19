using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>Schema Web 测试夹具：真实的 1x1 PNG、Paper 插件 JAR 与 SDK3 YAML/Lua 安装包。</summary>
internal static class SchemaWebFixtures
{
    public const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    public static readonly byte[] Png = Convert.FromBase64String(PngBase64);

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static void Write(ZipArchive archive, string name, string text) => Write(archive, name, Encoding.UTF8.GetBytes(text));

    public static void Write(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var output = entry.Open();
        output.Write(bytes, 0, bytes.Length);
    }

    public static byte[] BuildPluginJar(string version)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("plugin.yml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write($"name: TestPlugin\nversion: '{version}'\nmain: example.Test\n");
        }
        return memory.ToArray();
    }

    public static string BuildYamlPluginZip(string directory, string id = "test.alpha")
    {
        var manifest = """
        {
          "id": "test.alpha",
          "version": "1.0.0",
          "sdkVersion": 3,
          "server": "paper",
          "engine": "yaml",
          "name": "Alpha 面板",
          "description": "测试用 YAML 插件",
          "authors": ["Tester"],
          "license": "MIT",
          "homepage": "https://example.com/alpha",
          "icon": "logo",
          "assets": [
            {"id":"logo","mediaType":"image/png","path":"assets/icon.png","sha256":"__SHA__","size":__SIZE__}
          ],
          "actions": {
            "list-config": {"kind":"file","operation":"list","root":"minecraft"},
            "read-config": {"kind":"file","operation":"read","root":"minecraft"},
            "write-config": {"kind":"file","operation":"write","root":"minecraft"},
            "download-config": {"kind":"file","operation":"download","root":"minecraft"},
            "diagnostics": {"kind":"host-task","taskId":"server-status"}
          },
          "preflight": [{"kind":"minecraftPlugin","id":"TestPlugin","version":"1.0.0"}]
        }
        """.Replace("test.alpha", id).Replace("__SHA__", Sha256(Png)).Replace("__SIZE__", Png.Length.ToString());
        const string ui = """
        <panel title="Alpha 面板">
          <section id="status" label="服务器状态">
            <badge id="lifecycle-status" label="运行状态" field="lifecycle" tone="primary"/>
            <metric id="players-count" label="在线玩家" field="player-summary"/>
            <list id="online-list" label="最近一次查询" field="online-players"/>
            <list id="activity-list" label="最近进出记录" field="activity"/>
            <image id="logo-image" label="插件图标" asset="logo"/>
          </section>
          <section id="controls" label="操作">
            <field id="greet-name" label="玩家名" field="name" placeholder="Steve"/>
            <button id="refresh" label="刷新在线玩家" action="refresh-players" tone="primary"/>
            <button id="greet" label="问候玩家" action="greet"/>
            <button id="list-config" label="列出配置" action="list-config"/>
            <button id="read-config" label="读取配置" action="read-config"/>
            <button id="write-config" label="写入配置" action="write-config"/>
            <button id="download-config" label="下载配置" action="download-config"/>
          </section>
        </panel>
        """;
        const string rules = """
        initial:
          lifecycle: "等待服务端日志"
          player-summary: "等待查询"
          online-players: ""
          activity: ""
        rules:
          started:
            prefix: "Starting minecraft server version "
            field: "lifecycle"
            value: "正在启动"
          ready:
            prefix: "Done ("
            contains: "For help, type"
            field: "lifecycle"
            value: "启动完成"
          stopping:
            prefix: "Stopping server"
            field: "lifecycle"
            value: "正在停止"
          players:
            prefix: "There are "
            field: "online-players"
            capture: "online"
          summary:
            prefix: "There are "
            contains: " players online:"
            field: "player-summary"
            capture: "online-summary"
          join:
            suffix: " joined the game"
            field: "activity"
            operation: "append"
            capture: "player-event"
          leave:
            suffix: " left the game"
            field: "activity"
            operation: "append"
            capture: "player-event"
        commands:
          refresh-players:
            text: "list"
          greet:
            text: "say hello {name}"
            inputs: "name:token"
        """;
        var path = Path.Combine(directory, "alpha-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(archive, "plugin.json", manifest);
            Write(archive, "ui.xml", ui);
            Write(archive, "rules.yaml", rules);
            Write(archive, "assets/icon.png", Png);
        }
        return path;
    }

    public static string BuildLuaPluginZip(string directory)
    {
        var manifest = """
        {
          "id": "test.lua", "version": "1.0.0", "sdkVersion": 3, "server": "paper", "engine": "lua",
          "name": "Lua 面板", "description": "测试用 Lua 插件", "authors": ["Tester"], "license": "MIT",
          "homepage": "https://example.com/lua", "icon": "logo",
          "assets": [{"id":"logo","mediaType":"image/png","path":"assets/icon.png","sha256":"__SHA__","size":__SIZE__}],
          "actions": {"list-config": {"kind": "file", "operation": "list", "root": "minecraft"}}
        }
        """.Replace("__SHA__", Sha256(Png)).Replace("__SIZE__", Png.Length.ToString());
        const string lua = """
        return {
            initial = { lifecycle = "init", action = "" },
            commands = { refresh = { text = "list" } },
            on_log = function(line, state)
                if string.sub(line, 1, 5) == "Done " then return { lifecycle = "running" } end
                return {}
            end,
            on_action = function(result, state)
                return { action = result.actionId .. ":" .. result.status }
            end
        }
        """;
        const string ui = """
        <panel title="Lua 面板">
          <section id="status" label="状态">
            <badge id="lifecycle" label="服务端" field="lifecycle" tone="primary"/>
            <text id="action" label="动作回执" field="action"/>
            <image id="logo" label="图标" asset="logo"/>
            <button id="refresh" label="查询玩家" action="refresh"/>
            <button id="list-config" label="列出配置" action="list-config"/>
          </section>
        </panel>
        """;
        var path = Path.Combine(directory, "lua-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(archive, "plugin.json", manifest);
            Write(archive, "ui.xml", ui);
            Write(archive, "business.lua", lua);
            Write(archive, "assets/icon.png", Png);
        }
        return path;
    }
}
