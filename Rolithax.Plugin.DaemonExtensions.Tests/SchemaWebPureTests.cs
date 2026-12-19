using System.Text;
using System.Text.Json;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>不依赖原生运行时的纯逻辑测试：插件源规范/解析、库绑定隔离、文件沙箱、日志回放选取。</summary>
public sealed class SchemaWebPureTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rolithax-schema-web-pure-");

    [Theory]
    [InlineData("https://github.com/WLudy1012/rolithax-schema-plugins", "https://github.com/WLudy1012/rolithax-schema-plugins")]
    [InlineData("  https://github.com/WLudy1012/rolithax-schema-plugins/  ", "https://github.com/WLudy1012/rolithax-schema-plugins")]
    [InlineData("https://github.com/WLudy1012/rolithax-schema-plugins.git", "https://github.com/WLudy1012/rolithax-schema-plugins")]
    [InlineData("https://gitlab.com/group/sub/project/", "https://gitlab.com/group/sub/project")]
    [InlineData("https://example.com/schema/README.md", "https://example.com/schema/README.md")]
    public void NormalizeSourceAcceptsRepositoryAndReadmeUrls(string input, string expected) =>
        Assert.Equal(expected, SchemaRepositoryClient.NormalizeSource(input));

    [Theory]
    [InlineData("http://github.com/a/b")]
    [InlineData("https://github.com/a")]
    [InlineData("https://github.com/a/b/tree/main")]
    [InlineData("https://github.com/a/b?tab=readme")]
    [InlineData("https://github.com/a/b#readme")]
    [InlineData("https://user:pass@github.com/a/b")]
    [InlineData("https://example.com/schema/index.json")]
    [InlineData("https://gitlab.com/onlyone")]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeSourceRejectsInvalidOrUnsafeUrls(string input) =>
        Assert.ThrowsAny<ArgumentException>(() => SchemaRepositoryClient.NormalizeSource(input));

    [Fact]
    public void SourcesDefaultToOfficialAndPersistNormalizedDeduplicatedList()
    {
        var client = new SchemaRepositoryClient(_root.FullName);
        Assert.Equal([SchemaRepositoryClient.DefaultSource], client.LoadSources());
        client.SaveSources([
            "https://github.com/a/one/",
            "https://github.com/a/one.git",
            "https://gitlab.com/g/p",
            "https://example.com/s/README.md",
        ]);
        Assert.Equal(["https://github.com/a/one", "https://gitlab.com/g/p", "https://example.com/s/README.md"], client.LoadSources());
        // 新实例从磁盘读取，验证落盘。
        Assert.Equal(client.LoadSources(), new SchemaRepositoryClient(_root.FullName).LoadSources());
        var tooMany = Enumerable.Range(0, 33).Select(index => $"https://github.com/a/repo{index}").ToArray();
        Assert.Throws<InvalidDataException>(() => client.SaveSources(tooMany));
        Assert.ThrowsAny<ArgumentException>(() => client.SaveSources(["http://github.com/a/b"]));
        File.WriteAllText(Path.Combine(_root.FullName, "sources.json"), "{not json");
        Assert.Equal([SchemaRepositoryClient.DefaultSource], client.LoadSources());
    }

    [Fact]
    public void ParseReadmeSupportsModernIndexAndLegacyIndex()
    {
        var sha = new string('a', 64);
        var modern = """
        {
          "schemaVersion": 2,
          "id": "test.source",
          "name": "Test Source",
          "description": "A test source",
          "homepage": "https://example.com/source",
          "authors": ["Tester"],
          "icon": {"mediaType":"image/png","path":"icons/repo.png","sha256":"SHA","size":42},
          "plugins": [
            {
              "id":"example.one","name":"Example One","version":"1.2.3","description":"one","engine":"yaml","sdkVersion":3,
              "license":"MIT","homepage":"https://example.com/one","authors":["Tester"],
              "compatibility":{"versions":["1.20.x","1.21.x"]},
              "icon":{"mediaType":"image/png","path":"icons/one.png","sha256":"SHA","size":10},
              "source":{"type":"files","path":"plugins/one","files":[
                {"path":"plugin.json","sha256":"SHA","size":10},
                {"path":"rules.yaml","sha256":"SHA","size":20},
                {"path":"ui.xml","sha256":"SHA","size":30}
              ]}
            },
            {
              "id":"example.two","name":"Example Two","version":"0.1.0","description":"two","engine":"lua","sdkVersion":3,
              "license":"MIT","homepage":"https://example.com/two","authors":["Tester"],
              "icon":{"mediaType":"image/png","path":"icons/two.png","sha256":"SHA","size":12},
              "source":{"type":"package","url":"https://example.com/two.zip","sha256":"SHA","size":100}
            }
          ]
        }
        """.Replace("SHA", sha);
        var readme = "```rolithax-schema-repository-v2\n" + modern + "\n```\n";
        var filesBase = new Uri("https://raw.githubusercontent.com/WLudy1012/repo/abc/");
        var catalog = SchemaRepositoryClient.ParseReadme("https://github.com/WLudy1012/repo", "abc", filesBase, readme);
        Assert.Equal("test.source", catalog.Id);
        Assert.Equal("Test Source", catalog.Name);
        Assert.Equal("abc", catalog.Revision);
        Assert.Equal("Tester", Assert.Single(catalog.Authors!));
        Assert.NotNull(catalog.Icon);
        Assert.Equal(2, catalog.Plugins.Count);
        var first = catalog.Plugins[0];
        Assert.Equal("example.one", first.Id);
        Assert.Equal("yaml", first.Engine);
        Assert.Equal(3, first.SdkVersion);
        Assert.Equal("files", first.SourceType);
        Assert.Equal("声明版本：1.20.x、1.21.x", first.Compatibility);
        Assert.Equal(["plugin.json", "rules.yaml", "ui.xml"], first.Files.Select(file => file.Path));
        Assert.Equal("icon", first.Icon?.Id); // 源级图标资产使用固定 id "icon"（与 Launcher 一致）
        Assert.Equal("icons/one.png", first.Icon?.Path);
        var second = catalog.Plugins[1];
        Assert.Equal("package", second.SourceType);
        Assert.Equal("https://example.com/two.zip", second.PackageUrl?.AbsoluteUri);
        Assert.Equal(100, second.Size);
        Assert.Equal(sha, second.Sha256);

        var legacy = """
        {
          "schemaVersion": 1,
          "id": "legacy.source",
          "name": "Legacy",
          "description": "old format",
          "plugins": [{
            "id":"example.old","name":"Old","version":"1.0.0","description":"old","engine":"yaml","sdkVersion":2,
            "source":{"type":"files","path":"plugins/old","files":[
              {"path":"plugin.json","sha256":"SHA","size":10},
              {"path":"rules.yaml","sha256":"SHA","size":20},
              {"path":"ui.xml","sha256":"SHA","size":30}
            ]}
          }]
        }
        """.Replace("SHA", sha);
        var oldCatalog = SchemaRepositoryClient.ParseReadme("https://github.com/WLudy1012/old", "rev", filesBase,
            "```rolithax-schema-repository\n" + legacy + "\n```\n");
        var old = Assert.Single(oldCatalog.Plugins);
        Assert.Equal("legacy.source", oldCatalog.Id);
        Assert.Equal("example.old", old.Id);
        Assert.Empty(old.Authors ?? []);
        Assert.Null(oldCatalog.Icon);
    }

    [Fact]
    public void ParseReadmeRejectsMissingDuplicateOrInvalidIndex()
    {
        var filesBase = new Uri("https://example.com/");
        Assert.Throws<InvalidDataException>(() => SchemaRepositoryClient.ParseReadme("https://example.com/README.md", "r", filesBase, "# no index"));
        var sha = new string('b', 64);
        var duplicate = """
        {"schemaVersion":1,"id":"dup.source","plugins":[
          {"id":"example.dup","version":"1.0.0","engine":"yaml","sdkVersion":2,"source":{"type":"files","path":"p","files":[
            {"path":"plugin.json","sha256":"__SHA__","size":10},{"path":"rules.yaml","sha256":"__SHA__","size":20},{"path":"ui.xml","sha256":"__SHA__","size":30}]}},
          {"id":"example.dup","version":"1.0.1","engine":"yaml","sdkVersion":2,"source":{"type":"files","path":"p","files":[
            {"path":"plugin.json","sha256":"__SHA__","size":10},{"path":"rules.yaml","sha256":"__SHA__","size":20},{"path":"ui.xml","sha256":"__SHA__","size":30}]}}
        ]}
        """.Replace("__SHA__", sha);
        Assert.Throws<InvalidDataException>(() => SchemaRepositoryClient.ParseReadme("https://example.com/README.md", "r", filesBase,
            "```rolithax-schema-repository\n" + duplicate + "\n```\n"));
        Assert.Throws<InvalidDataException>(() => SchemaRepositoryClient.ParseReadme("https://example.com/README.md", "r", filesBase,
            "```rolithax-schema-repository\n{\"schemaVersion\":9,\"id\":\"x\"}\n```\n"));
        var badPackage = """
        {"schemaVersion":2,"id":"bad.source","name":"Bad","description":"d","homepage":"https://example.com","authors":["A"],
         "plugins":[{"id":"example.bad","name":"Bad","version":"1.0.0","description":"d","engine":"yaml","sdkVersion":3,
           "license":"MIT","homepage":"https://example.com","authors":["A"],
           "source":{"type":"package","url":"http://example.com/bad.zip","sha256":"__SHA__","size":10}}]}
        """.Replace("__SHA__", sha);
        Assert.ThrowsAny<ArgumentException>(() => SchemaRepositoryClient.ParseReadme("https://example.com/README.md", "r", filesBase,
            "```rolithax-schema-repository-v2\n" + badPackage + "\n```\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("../outside")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\b")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("a/.")]
    [InlineData("CON")]
    [InlineData("dir/NUL.txt")]
    [InlineData("trailing.")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("bad:name")]
    [InlineData("bad*name")]
    [InlineData("bad\u0001name")]
    public void FileSandboxRejectsTraversalAbsoluteControlAndReservedPaths(string path) =>
        Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ValidateRelative(path, allowEmpty: false));

    [Theory]
    [InlineData("")]
    [InlineData("config.yml")]
    [InlineData("plugins/example/config.yml")]
    [InlineData("目录/文件 名.txt")]
    [InlineData("100%.txt")]
    [InlineData("backup-1.2.3.tar.gz")]
    public void FileSandboxAcceptsSafeRelativePaths(string path)
    {
        var parts = SchemaFileSandbox.ValidateRelative(path, allowEmpty: true);
        Assert.Equal(path.Length == 0 ? 0 : path.Split('/').Length, parts.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("CON")]
    [InlineData("com1.log")]
    [InlineData("x.")]
    public void FileSandboxRejectsInvalidSingleNames(string name) =>
        Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ValidateLeaf(name));

    [Fact]
    public void FileSandboxExecutesAllOperationsWithinRoot()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root.FullName, "instance")).FullName;
        Assert.IsType<SchemaWebEmptyResult>(SchemaFileSandbox.Execute(root, "mkdir", "sub", null, null, null, null));
        Assert.True(Directory.Exists(Path.Combine(root, "sub")));
        SchemaFileSandbox.Execute(root, "write", "sub/hello.txt", null, "hello 世界", null, null);
        Assert.Equal("hello 世界", File.ReadAllText(Path.Combine(root, "sub", "hello.txt")));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "sub"), ".rolithax-*.tmp"));

        var list = Assert.IsType<SchemaWebFileListResult>(SchemaFileSandbox.Execute(root, "list", "", null, null, null, null));
        Assert.Contains(list.Entries, entry => entry.Name == "sub" && entry.IsDirectory);
        Assert.DoesNotContain(list.Entries, entry => entry.Name.StartsWith(".rolithax-", StringComparison.Ordinal));
        var subList = Assert.IsType<SchemaWebFileListResult>(SchemaFileSandbox.Execute(root, "list", "sub", null, null, null, null));
        Assert.Contains(subList.Entries, entry => entry.Name == "hello.txt" && !entry.IsDirectory);

        Assert.Equal("hello 世界", Assert.IsType<SchemaWebReadResult>(SchemaFileSandbox.Execute(root, "read", "sub/hello.txt", null, null, null, null)).Content);
        var download = Assert.IsType<SchemaWebDownloadResult>(SchemaFileSandbox.Execute(root, "download", "sub/hello.txt", null, null, null, null));
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("hello 世界")), download.ContentBase64);
        Assert.Equal("hello.txt", download.Name);
        Assert.Equal(Encoding.UTF8.GetByteCount("hello 世界"), download.Size);

        // upload：目录 + name + Base64；写文本覆盖也支持目录 + name。
        SchemaFileSandbox.Execute(root, "upload", "sub", "binary.bin", null, Convert.ToBase64String([1, 2, 3, 4]), null);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Path.Combine(root, "sub", "binary.bin")));
        SchemaFileSandbox.Execute(root, "write", "sub", "named.txt", "by name", null, null);
        Assert.Equal("by name", File.ReadAllText(Path.Combine(root, "sub", "named.txt")));
        SchemaFileSandbox.Execute(root, "write", "sub/named.txt", null, "overwritten", null, null);
        Assert.Equal("overwritten", File.ReadAllText(Path.Combine(root, "sub", "named.txt")));

        SchemaFileSandbox.Execute(root, "rename", "sub/hello.txt", null, null, null, "sub/renamed.txt");
        Assert.False(File.Exists(Path.Combine(root, "sub", "hello.txt")));
        Assert.True(File.Exists(Path.Combine(root, "sub", "renamed.txt")));
        // rename 缺 targetPath → 400
        Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "rename", "sub/renamed.txt", null, null, null, null));
        SchemaFileSandbox.Execute(root, "rename", "sub/renamed.txt", "renamed-by-name.txt", null, null, null);
        Assert.True(File.Exists(Path.Combine(root, "sub", "renamed-by-name.txt")));

        // 冲突与非法的显式错误。
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "mkdir", "sub", null, null, null, null)).Status);
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "missing/a.txt", null, "x", null, null)).Status);
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "mkdir", "missing/child", null, null, null, null)).Status);
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "rename", "sub/named.txt", null, null, null, "sub/renamed-by-name.txt")).Status);
        Assert.Equal(404, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "nope.txt", null, null, null, null)).Status);
        Assert.Equal(404, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "delete", "nope.txt", null, null, null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "../escape.txt", null, "x", null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "/etc/passwd", null, null, null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "", null, null, null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "CON", null, "x", null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "sub", "..", "x", null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "upload", "sub", "a:b", null, "AA==", null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "sub/x.txt", null, null, "%%%", null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "sub/x.txt", null, null, null, null)).Status);
        Assert.Equal(413, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "sub/big.txt", null, new string('a', SchemaFileSandbox.FileLimit + 1), null, null)).Status);
        Assert.False(File.Exists(Path.Combine(root, "sub", "big.txt")));

        // 二进制读取不是 UTF-8 时给出可读错误，download 仍可用。
        File.WriteAllBytes(Path.Combine(root, "sub", "raw.bin"), [0xFF, 0xFE, 0x00, 0x01]);
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "sub/raw.bin", null, null, null, null)).Status);
        Assert.Equal(Convert.ToBase64String([0xFF, 0xFE, 0x00, 0x01]),
            Assert.IsType<SchemaWebDownloadResult>(SchemaFileSandbox.Execute(root, "download", "sub/raw.bin", null, null, null, null)).ContentBase64);

        // >256 KiB 的读取/下载拒绝。
        File.WriteAllBytes(Path.Combine(root, "sub", "huge.txt"), new byte[SchemaFileSandbox.FileLimit + 1]);
        Assert.Equal(413, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "sub/huge.txt", null, null, null, null)).Status);
        Assert.Equal(413, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "download", "sub/huge.txt", null, null, null, null)).Status);

        SchemaFileSandbox.Execute(root, "delete", "sub/named.txt", null, null, null, null);
        Assert.False(File.Exists(Path.Combine(root, "sub", "named.txt")));
        SchemaFileSandbox.Execute(root, "delete", "sub", null, null, null, null);
        Assert.False(Directory.Exists(Path.Combine(root, "sub")));
    }

    [Fact]
    public void FileSandboxRefusesSymlinksWhenPlatformAllowsCreatingThem()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root.FullName, "symlink-root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root.FullName, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // Windows 未开启开发者模式/无权限时跳过符号链接断言。
        }
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "read", "link/secret.txt", null, null, null, null)).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "write", "link/created.txt", null, "x", null, null)).Status);
        Assert.False(File.Exists(Path.Combine(outside, "created.txt")));
        var list = Assert.IsType<SchemaWebFileListResult>(SchemaFileSandbox.Execute(root, "list", "", null, null, null, null));
        Assert.DoesNotContain(list.Entries, entry => entry.Name == "link");
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.Execute(root, "delete", "link", null, null, null, null)).Status);
        Assert.True(Directory.Exists(outside));
        Directory.Delete(link);
    }

    [Fact]
    public void SandboxRootsFollowInstanceLayout()
    {
        var basePath = Directory.CreateDirectory(Path.Combine(_root.FullName, "layout-instance")).FullName;
        foreach (var directory in new[] { "server", "server/plugins", "server/mods", "config", "plugins", "extra" })
            Directory.CreateDirectory(Path.Combine(basePath, directory));
        var minecraft = new InstanceLayout("minecraft", "server", [], "server/plugins", "server/mods", "server/server.properties");
        Assert.Equal(basePath, SchemaFileSandbox.ResolveRoot(minecraft, basePath, "instance"));
        Assert.Equal(Path.Combine(basePath, "server"), SchemaFileSandbox.ResolveRoot(minecraft, basePath, "minecraft"));
        Assert.Equal(Path.Combine(basePath, "server", "plugins"), SchemaFileSandbox.ResolveRoot(minecraft, basePath, "plugins"));
        Assert.Equal(Path.Combine(basePath, "server", "mods"), SchemaFileSandbox.ResolveRoot(minecraft, basePath, "mods"));
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ResolveRoot(minecraft, basePath, "mcdr-config")).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ResolveRoot(minecraft, basePath, "etc")).Status);

        var mcdr = new InstanceLayout("mcdr", "server", ["plugins", "extra"], "server/plugins", "server/mods", "server/server.properties");
        Assert.Equal(Path.Combine(basePath, "config"), SchemaFileSandbox.ResolveRoot(mcdr, basePath, "mcdr-config"));
        Assert.Equal(Path.Combine(basePath, "plugins"), SchemaFileSandbox.ResolveRoot(mcdr, basePath, "mcdr-plugins"));

        var missingLayout = new InstanceLayout("minecraft", "missing-game", [], "plugins", "mods", "server.properties");
        Assert.Equal(409, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ResolveRoot(missingLayout, basePath, "minecraft")).Status);
        Assert.Equal(400, Assert.Throws<SchemaWebException>(() => SchemaFileSandbox.ResolveRoot(minecraft, basePath, "../escape")).Status);
    }

    [Fact]
    public void ReplaySelectionKeepsNativeTailBudgetAndOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var many = Enumerable.Range(0, 300).Select(index => $"line-{index}").ToList();
        var selected = SchemaWebRuntime.SelectReplayLines(many, token);
        Assert.Equal(256, selected.Count);
        Assert.Equal("line-44", selected[0]);
        Assert.Equal("line-299", selected[^1]);

        var huge = many.Take(10).Append(new string('x', 9000)).ToList();
        var withHuge = SchemaWebRuntime.SelectReplayLines(huge, token);
        Assert.Equal(11, withHuge.Count);
        Assert.Equal(9000, withHuge[^1].Length);

        var longLines = Enumerable.Range(0, 200).Select(index => $"{index:D3}" + new string('y', 1997)).ToList();
        var limited = SchemaWebRuntime.SelectReplayLines(longLines, token);
        Assert.Equal(131, limited.Count); // 131 * 2000 = 262000 <= 262144；132 行超限
        Assert.Equal("069", limited[0][..3]);
        Assert.Equal("199", limited[^1][..3]);

        var withBlanks = Enumerable.Range(0, 300).Select(index => index < 100 ? "   " : $"line-{index}").ToList();
        var blanks = SchemaWebRuntime.SelectReplayLines(withBlanks, token);
        Assert.Equal(300, blanks.Count); // 空白行不占原生历史额度，但仍按顺序回放
        Assert.Empty(SchemaWebRuntime.SelectReplayLines([], token));
    }

    [Fact]
    public void LibraryBindingsAreIsolatedByUserAndInstanceAndUninstallClearsThem()
    {
        var storage = Directory.CreateDirectory(Path.Combine(_root.FullName, "library-root")).FullName;
        var digest = new string('c', 64);
        var state = new
        {
            installations = new[]
            {
                new
                {
                    metadata = new
                    {
                        id = "test.lib", name = "Lib", version = "1.0.0", description = "d", engine = "yaml",
                        sdkVersion = 3, authors = new[] { "A" }, license = "MIT", homepage = "https://example.com", icon = (string?)null,
                    },
                    digest, source = "https://github.com/a/b", revision = "rev", catalogIcon = (object?)null, iconAssetId = (string?)null,
                },
            },
            bindings = Array.Empty<object>(),
        };
        File.WriteAllText(Path.Combine(storage, "library.json"), JsonSerializer.Serialize(state, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var library = new SchemaLibrary(storage);
        var installation = library.Find("test.lib")!;
        Assert.Null(library.Find("missing"));
        Assert.Null(library.Binding("u1", "1"));
        library.Bind("u1", "1", installation, ["refresh", "refresh", "list-config"], acceptUnknown: true);
        library.Bind("u2", "1", installation, []);
        library.Bind("u1", "2", installation, ["refresh"]);
        Assert.Equal(["refresh", "list-config"], library.Binding("u1", "1")!.Value.Binding.Grants);
        Assert.True(library.Binding("u1", "1")!.Value.Binding.AcceptUnknown);
        Assert.Equal([], library.Binding("u2", "1")!.Value.Binding.Grants);
        Assert.NotNull(library.Binding("u1", "2"));
        Assert.Null(library.Binding("u2", "2"));
        Assert.Equal(3, library.BindingsForPlugin("test.lib").Length);

        library.ClearBinding("u1", "1");
        Assert.Null(library.Binding("u1", "1"));
        Assert.NotNull(library.Binding("u2", "1"));
        Assert.NotNull(library.Binding("u1", "2"));

        var other = new SchemaInstallation(installation.Metadata, new string('d', 64), installation.Source, installation.Revision);
        Assert.Throws<InvalidDataException>(() => library.Bind("u9", "9", other, []));

        var packages = Directory.CreateDirectory(Path.Combine(storage, "packages")).FullName;
        var packageFile = Path.Combine(packages, digest + ".zip");
        File.WriteAllBytes(packageFile, [1, 2, 3]);
        library.Uninstall(installation);
        Assert.Empty(library.Installed());
        Assert.Empty(library.BindingsForPlugin("test.lib"));
        Assert.Null(library.Binding("u2", "1"));
        Assert.Null(library.Binding("u1", "2"));
        Assert.False(File.Exists(packageFile));

        // 新实例从磁盘读取卸载结果。
        var reloaded = new SchemaLibrary(storage);
        Assert.Empty(reloaded.Installed());
        Assert.Null(reloaded.Binding("u2", "1"));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
