using System.Text;
using QRCoder;

namespace MesApp.Client.Web.Shared;

/// <summary>
/// QRコードのSVG生成（帳票・ラベル発行。Spec.md 3.8 帳票・ラベル発行基盤）。
/// <para>
/// 符号化（誤り訂正を含む）は QRCoder に任せ、描画だけをここで行う（Code39・Code128 と同じく SVG の文字列を返す）。
/// 誤り訂正レベルは M（約15%の汚れ・欠けまで読める）。中身は番号の文字列だけにする。
/// </para>
/// </summary>
public static class QrCodeSvg
{
    /// <summary>1モジュールの幅（CSSのpx。2px≒0.53mm。番号ならおおむね25〜29モジュール四方＝約15〜18mm角に収まる）</summary>
    private const int ModuleWidth = 2;

    /// <summary>QRコードのSVGマークアップを生成する（周囲の余白4モジュールを含む）</summary>
    public static string ToSvg(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix; // 余白（4モジュール）込み
        var size = matrix.Count;

        // 横に続く黒モジュールを1つの矩形にまとめる（要素数を減らす）
        var cells = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            var row = matrix[y];
            var x = 0;
            while (x < size)
            {
                if (!row[x])
                {
                    x++;
                    continue;
                }
                var start = x;
                while (x < size && row[x]) x++;
                cells.Append($"<rect x=\"{start}\" y=\"{y}\" width=\"{x - start}\" height=\"1\"/>");
            }
        }

        var px = size * ModuleWidth;
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{px}\" height=\"{px}\" viewBox=\"0 0 {size} {size}\" " +
               $"shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"{System.Net.WebUtility.HtmlEncode(text)}\">" +
               $"<g fill=\"#000\">{cells}</g></svg>";
    }
}
