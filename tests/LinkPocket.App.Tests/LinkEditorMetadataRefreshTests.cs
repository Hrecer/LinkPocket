using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinkPocket.Contracts;
using LinkPocket.ViewModels;
using Xunit;

namespace LinkPocket.App.Tests;

/// <summary>
/// 编辑器「一键解析」的字段归属：**「只补缺」只认用户自己填的内容**。
/// <para>
/// 上一次解析自动填入的标题/描述属于"那个 URL"，URL 换了目标就作废——
/// 否则 A 成功 → B 失败 → C 成功时，C 的解析会因"标题非空"被跳过，界面永远停在 A 的结果上（实测复现）。
/// 抓取结果经 <see cref="IEngine"/> 装饰器注入，不碰真实网络（成功路径另由交付前手验覆盖）。
/// </para>
/// </summary>
public class LinkEditorMetadataRefreshTests
{
    [Fact]
    public async Task 换链接后重新解析_上一站自动填入的标题描述被替换()
    {
        var (_, engine, dbPath) = AppTestEnv.Create();
        try
        {
            var responses = new Dictionary<string, MetadataDto?>
            {
                ["https://first.example/"] = new() { Title = "第一个站点", Description = "第一个描述", FaviconUrl = "" },
                ["https://second.example/"] = null,   // 彻底失败（引擎抛错）
                ["https://third.example/"] = new() { Title = "第三个站点", Description = "第三个描述", FaviconUrl = "" },
            };
            var vm = new BrowserViewModel(new EngineClient(new MetadataStubEngine(
                engine, url => responses.GetValueOrDefault(url))));
            await vm.LoadAsync(null);
            vm.NewLinkCommand.Execute(null);
            var editor = Assert.IsType<LinkEditorViewModel>(vm.EditorPage);

            editor.Url = "https://first.example/";
            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.Equal("第一个站点", editor.LinkTitle);
            Assert.Equal("第一个描述", editor.Description);

            // 换到无效地址：上一站解析出来的值不属于新目标，先作废（新一次解析失败也不会把它们留下）
            editor.Url = "https://second.example/";
            Assert.Equal("", editor.LinkTitle);
            Assert.Equal("", editor.Description);

            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.True(editor.HasBanner, "解析彻底失败必须留下提示");
            Assert.Equal("", editor.LinkTitle);

            // 再换到另一个有效地址：解析结果必须真的落到字段上
            editor.Url = "https://third.example/";
            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.Equal("第三个站点", editor.LinkTitle);
            Assert.Equal("第三个描述", editor.Description);
            Assert.False(editor.HasBanner);
        }
        finally
        {
            AppTestEnv.Delete(dbPath);
        }
    }

    [Fact]
    public async Task 换链接_用户自己填的标题描述不动_一键解析也不覆盖()
    {
        var (_, engine, dbPath) = AppTestEnv.Create();
        try
        {
            var responses = new Dictionary<string, MetadataDto?>
            {
                ["https://first.example/"] = new() { Title = "站点标题", Description = "站点描述", FaviconUrl = "" },
                ["https://second.example/"] = new() { Title = "另一个标题", Description = "另一个描述", FaviconUrl = "" },
            };
            var vm = new BrowserViewModel(new EngineClient(new MetadataStubEngine(
                engine, url => responses.GetValueOrDefault(url))));
            await vm.LoadAsync(null);
            vm.NewLinkCommand.Execute(null);
            var editor = Assert.IsType<LinkEditorViewModel>(vm.EditorPage);

            editor.Url = "https://first.example/";
            editor.LinkTitle = "我填的标题";
            editor.Description = "我填的描述";
            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.Equal("我填的标题", editor.LinkTitle);
            Assert.Equal("我填的描述", editor.Description);

            editor.Url = "https://second.example/";
            Assert.Equal("我填的标题", editor.LinkTitle);
            Assert.Equal("我填的描述", editor.Description);

            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.Equal("我填的标题", editor.LinkTitle);
            Assert.Equal("我填的描述", editor.Description);
        }
        finally
        {
            AppTestEnv.Delete(dbPath);
        }
    }

    [Fact]
    public async Task 编辑旧链接改网址_旧标题描述作废_解析结果能覆盖()
    {
        var (_, engine, dbPath) = AppTestEnv.Create();
        try
        {
            var seed = new EngineClient(engine);
            var created = await seed.LinkCreateAsync("https://old.example/", title: "旧站点标题",
                description: "旧站点描述", autoFetchMetadata: false);
            var linkId = created.Data!.LinkId;

            var responses = new Dictionary<string, MetadataDto?>
            {
                ["https://new.example/"] = new() { Title = "新站点标题", Description = "新站点描述", FaviconUrl = "" },
            };
            var vm = new BrowserViewModel(new EngineClient(new MetadataStubEngine(
                engine, url => responses.GetValueOrDefault(url))));
            await vm.LoadAsync(null);
            vm.OpenEditorForEdit(linkId);
            var editor = Assert.IsType<LinkEditorViewModel>(vm.EditorPage);
            Assert.True(await WaitUntilAsync(() => !editor.IsLoading && editor.LinkTitle == "旧站点标题"),
                "编辑页未在超时内完成预填");

            // 改地址 = 换目标：旧链接预填、且用户没改过的标题/描述先作废
            editor.Url = "https://new.example/";
            Assert.Equal("", editor.LinkTitle);
            Assert.Equal("", editor.Description);

            editor.FetchMetadataCommand.Execute(null);
            await WaitUntilAsync(() => !editor.IsFetching);
            Assert.Equal("新站点标题", editor.LinkTitle);
            Assert.Equal("新站点描述", editor.Description);
        }
        finally
        {
            AppTestEnv.Delete(dbPath);
        }
    }

    [Fact]
    public async Task 编辑旧链接_用户改过的标题描述不随网址作废()
    {
        var (_, engine, dbPath) = AppTestEnv.Create();
        try
        {
            var seed = new EngineClient(engine);
            var created = await seed.LinkCreateAsync("https://old.example/", title: "旧站点标题",
                description: "旧站点描述", autoFetchMetadata: false);
            var vm = new BrowserViewModel(new EngineClient(new MetadataStubEngine(engine, _ => null)));
            await vm.LoadAsync(null);
            vm.OpenEditorForEdit(created.Data!.LinkId);
            var editor = Assert.IsType<LinkEditorViewModel>(vm.EditorPage);
            Assert.True(await WaitUntilAsync(() => !editor.IsLoading && editor.LinkTitle == "旧站点标题"),
                "编辑页未在超时内完成预填");

            editor.LinkTitle = "我改的标题";
            editor.Description = "我改的描述";
            editor.Url = "https://new.example/";

            Assert.Equal("我改的标题", editor.LinkTitle);
            Assert.Equal("我改的描述", editor.Description);
        }
        finally
        {
            AppTestEnv.Delete(dbPath);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    /// <summary>只替换 <c>links.metadata_fetch</c> 的回答，其余命令照常落到真实引擎。</summary>
    private sealed class MetadataStubEngine(IEngine inner, Func<string, MetadataDto?> fetch) : IEngine
    {
        public Task<T> QueryAsync<T>(string query, object? args = null,
            CallOptions? options = null, CancellationToken ct = default)
        {
            if (query != "links.metadata_fetch")
                return inner.QueryAsync<T>(query, args, options, ct);

            var url = (string)args!.GetType().GetProperty("url")!.GetValue(args)!;
            var metadata = fetch(url);
            if (metadata is null)
                throw new EngineException(EngineErrors.Of(EngineErrors.NetworkError, "stub network failure"));
            return Task.FromResult((T)(object)metadata);
        }

        public Task<CommandResult<T>> ExecuteAsync<T>(string command, object? args = null,
            CallOptions? options = null, CancellationToken ct = default)
            => inner.ExecuteAsync<T>(command, args, options, ct);

        public EngineManifest Describe(string? category = null) => inner.Describe(category);
        public void InvalidateQueryCache(IReadOnlyList<string>? eventNames = null) => inner.InvalidateQueryCache(eventNames);
        public IEventBus Events => inner.Events;
        public IEventStore EventStore => inner.EventStore;
        public IBatchEngine? Batch => inner.Batch;
        public EngineRuntimeStats RuntimeStats => inner.RuntimeStats;
    }
}