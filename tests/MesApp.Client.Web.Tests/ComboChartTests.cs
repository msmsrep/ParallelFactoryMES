using System.Globalization;
using Bunit;
using MesApp.Client.Web.Shared.Charts;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Client.Web.Tests;

/// <summary>
/// 棒と折れ線の複合グラフ（<see cref="ComboChart"/>）。ダッシュボード・生産計画・生産性の画面が使う共通部品で、
/// 棒の高さの誤りは目視では気づきにくいため、描いた座標で確認する。
/// </summary>
public class ComboChartTests : BunitContext
{
    public ComboChartTests()
    {
        // 全画面が文言の訳（L）を注入するため登録しておく（Spec.md 7.9）
        Services.AddLocalization();
    }

    [Fact]
    public void 積み上げた棒の高さは値に比例し下の棒の上に隙間なく乗る()
    {
        var component = Render<ComboChart>(p => p
            .Add(x => x.Labels, ["12-01"])
            .Add(x => x.Bars, [new ChartSeries("良品数", "green", [80m]), new ChartSeries("不良数", "red", [20m])]));

        var bars = component.FindAll("rect")
            .Select(r => (Y: Number(r.GetAttribute("y")), Height: Number(r.GetAttribute("height"))))
            .ToList();

        // 目盛りの上限は100、描画域の高さは180（下端 208）
        Assert.Equal([(64m, 144m), (28m, 36m)], bars);
    }

    private static decimal Number(string? value) => decimal.Parse(value!, CultureInfo.InvariantCulture);
}
