using Bunit;
using MesApp.Client.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace MesApp.Client.Web.Tests;

/// <summary>
/// カメラとUSBリーダーでの読み取り（<see cref="CameraScan"/>・<see cref="ScanInput"/>・<see cref="ScanSelect{TItem}"/>。Spec.md 3.8）。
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

    private sealed record Shelf(int Id, string Code);

    [Theory]
    [InlineData("a-02", 2, null, false)] // Code39 は英小文字が大文字になるので区別しない
    [InlineData("A-0", 0, "ありません", false)] // 前方一致では選ばない
    [InlineData("B-01", 0, "1件に決められません", false)]
    [InlineData(" a-02 ", 2, null, true)]
    [InlineData("A-0", 0, "ありません", true)]
    [InlineData("B-01", 0, "1件に決められません", true)]
    public async Task 一覧から選ぶ欄は番号が完全一致したものだけを選び決められなければ選択を外す(
        string code, int expected, string? message, bool usbReader)
    {
        SetUpScanner("ok");
        var selected = 1;
        var component = Render<ScanSelect<Shelf>>(p => p
            .Add(x => x.Items, [new(1, "A-01"), new(2, "A-02"), new(3, "B-01"), new(4, "b-01")])
            .Add(x => x.Value, 1)
            .Add(x => x.ValueChanged, v => selected = v)
            .Add(x => x.ValueOf, s => s.Id)
            .Add(x => x.LabelOf, s => s.Code)
            .Add(x => x.CodeOf, s => s.Code));

        if (usbReader)
        {
            // 文字を打ってから Enter を送る。確定するまでは選択を動かさない
            component.Find("input").Input(code);
            Assert.Equal(1, selected);
            component.Find("input").KeyUp("Enter");
            Assert.True(string.IsNullOrEmpty(component.Find("input").GetAttribute("value"))); // 続けて読み取れる
        }
        else
        {
            var camera = component.FindComponent<CameraScan>();
            await camera.InvokeAsync(() => camera.Instance.OnScanned(code));
        }

        Assert.Equal(expected, selected);
        Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture),
            component.Find("select").GetAttribute("value"));
        if (message is null)
        {
            Assert.Empty(component.FindAll(".text-danger"));
        }
        else
        {
            Assert.Contains(message, component.Find(".text-danger").TextContent, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void 一覧から選ぶ欄は何も読み取らずにEnterを押しても選択を変えない()
    {
        SetUpScanner("none");
        var selected = 1;
        var component = Render<ScanSelect<Shelf>>(p => p
            .Add(x => x.Items, [new(1, "A-01")])
            .Add(x => x.Value, 1)
            .Add(x => x.ValueChanged, v => selected = v)
            .Add(x => x.ValueOf, s => s.Id)
            .Add(x => x.LabelOf, s => s.Code)
            .Add(x => x.CodeOf, s => s.Code));

        component.Find("input").KeyUp("Enter");

        Assert.Equal(1, selected);
        Assert.Empty(component.FindAll(".text-danger"));
    }
}
