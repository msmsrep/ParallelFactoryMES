using Bunit;
using MesApp.Client.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace MesApp.Client.Web.Tests;

/// <summary>
/// カメラでの読み取り（<see cref="CameraScan"/> と <see cref="ScanInput"/>。Spec.md 3.8）。
/// スキャンできる欄すべてが使うため、端末ごとの出し分けと値の渡し方を横断的に確認する。
/// 読み取りそのもの（app.js）はブラウザで確かめる。
/// </summary>
public class CameraScanTests : BunitContext
{
    public CameraScanTests()
    {
        // 全画面が文言の訳（L）を注入するため登録しておく（Spec.md 7.9）
        Services.AddLocalization();
    }

    private void SetUpScanner(string check, string start = "ok")
    {
        JSInterop.Setup<string>("mesApp.scanner.check").SetResult(check);
        JSInterop.Setup<string>("mesApp.scanner.start", _ => true).SetResult(start);
        JSInterop.SetupVoid("mesApp.scanner.stop", _ => true).SetVoidResult();
    }

    [Fact]
    public void カメラの無い端末ではボタンを出さず入力欄だけにする()
    {
        SetUpScanner("none");

        var component = Render<ScanInput>(p => p.Add(x => x.ShowSubmit, false));

        Assert.Empty(component.FindAll("button"));
        Assert.Single(component.FindAll("input"));
    }

    [Fact]
    public void 前の版のスクリプトが残っていても入力欄は使える()
    {
        JSInterop.Setup<string>("mesApp.scanner.check").SetException(new JSException("check is not a function"));

        var component = Render<ScanInput>(p => p.Add(x => x.ShowSubmit, false));

        Assert.Empty(component.FindAll("button"));
        Assert.Single(component.FindAll("input"));
    }

    [Theory]
    [InlineData("insecure", "HTTPS")]
    [InlineData("denied", "許可されていません")]
    [InlineData("library", "読み込めませんでした")]
    [InlineData("failed", "開始できませんでした")]
    public void 開始できないときは理由を示して映像を閉じる(string reason, string expected)
    {
        SetUpScanner(reason == "insecure" ? "insecure" : "ok", reason);
        var component = Render<ScanInput>(p => p.Add(x => x.ShowSubmit, false));

        component.Find("button").Click();

        component.WaitForAssertion(() =>
            Assert.Contains(expected, component.Find(".text-danger").TextContent, StringComparison.Ordinal));
        Assert.Empty(component.FindAll("video"));
    }

    [Fact]
    public async Task 読み取った値を前後の空白を除いて入力欄と確定処理に渡す()
    {
        SetUpScanner("ok");
        string? bound = null, scanned = null;
        var component = Render<ScanInput>(p => p
            .Add(x => x.ShowSubmit, false)
            .Add(x => x.ValueChanged, v => bound = v)
            .Add(x => x.OnScan, v => scanned = v));
        component.Find("button").Click();
        Assert.Single(component.FindAll("video"));

        var camera = component.FindComponent<CameraScan>();
        await camera.InvokeAsync(() => camera.Instance.OnScanned(" LOT-1\n"));

        Assert.Equal("LOT-1", bound);
        Assert.Equal("LOT-1", scanned);
        Assert.Equal("LOT-1", component.Find("input").GetAttribute("value"));
        Assert.Empty(component.FindAll("video"));
    }

    [Fact]
    public async Task 別の欄でカメラを開くとこちらの映像を閉じる()
    {
        SetUpScanner("ok");
        var component = Render<ScanInput>(p => p.Add(x => x.ShowSubmit, false));
        component.Find("button").Click();

        var camera = component.FindComponent<CameraScan>();
        await camera.InvokeAsync(camera.Instance.OnStopped);

        Assert.Empty(component.FindAll("video"));
        Assert.Contains("カメラ", component.Find("button").TextContent, StringComparison.Ordinal);
    }
}
