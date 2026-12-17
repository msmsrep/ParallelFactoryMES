using System.Text.RegularExpressions;
using MesApp.Client.Web.Shared;

namespace MesApp.Client.Web.Tests;

/// <summary>
/// 帳票に印字するコードの生成（Spec.md 3.8 帳票・ラベル発行基盤）。全帳票が使い、
/// 符号化の誤りは画面の目視では気づけない（読めない・別の番号に読める）ため単体で確認する。
/// 期待値は別実装（ZXing.Net）で読み取れることを確かめた値。
/// </summary>
public class PrintCodeTests
{
    [Fact]
    public void Code128は数字の続くところだけコードセットCに切り替える()
    {
        // スタートB・M・O・コードC・20 26 12 18・コードB・"-0001-01"・チェックキャラクタ
        Assert.Equal(
            [104, 45, 47, 99, 20, 26, 12, 18, 100, 13, 16, 16, 16, 17, 13, 16, 17, 12],
            Code128.Symbols("MO20261218-0001-01"));
    }

    [Fact]
    public void Code128は途中の短い数字をBのまま出す()
    {
        Assert.Equal([104, 48, 42, 42, 17, 18, 19, 35, 55], Code128.Symbols("PJJ123C"));
    }

    [Fact]
    public void Code128は奇数桁の数字の先頭1桁をBで出して残りをCにする()
    {
        Assert.Equal([104, 17, 99, 23, 45, 67, 79], Code128.Symbols("1234567"));
    }

    [Fact]
    public void Code128は英小文字をそのまま表す()
    {
        Assert.Equal([104, 65, 66, 67, 90], Code128.Symbols("abc"));
    }

    [Fact]
    public void Code128はCode39より短い()
    {
        static double Width(string svg) => double.Parse(
            Regex.Match(svg, "width=\"([\\d.]+)\"").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

        Assert.True(Width(Code128.ToSvg("MO20261218-0001-01")) < Width(Code39.ToSvg("MO20261218-0001-01")) * 0.6);
    }

    [Fact]
    public void QRコードは番号を小さな正方形に収める()
    {
        var svg = QrCodeSvg.ToSvg("MO20261218-0001-01");

        // 25モジュール（バージョン2）＋余白4モジュール×2
        Assert.Contains("viewBox=\"0 0 29 29\"", svg);
    }
}
