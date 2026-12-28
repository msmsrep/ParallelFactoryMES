using System.Text;

namespace MesApp.Client.Web.Shared;

/// <summary>
/// Code128バーコードのSVG生成（帳票・ラベル発行。Spec.md 3.8 帳票・ラベル発行基盤）。
/// <para>
/// コードセットB（ASCIIの印字可能文字）を基本に、数字が4桁以上続くところ（途中は6桁以上）だけ
/// コードセットC（数字2桁を1シンボル）に切り替える。採番は日付・連番で数字が多いので、Code39より大幅に短くなる。
/// 対応外の文字（日本語など）は '-' に置換する（Code39と同じ扱い）。
/// </para>
/// </summary>
public static class Code128
{
    // シンボル値0〜106の幅（バー・スペース交互。数字はモジュール数）。106はストップ（末尾のバーを含む7エレメント）
    private static readonly string[] Patterns =
    [
        "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312", "132212", "221213",
        "221312", "231212", "112232", "122132", "122231", "113222", "123122", "123221", "223211", "221132",
        "221231", "213212", "223112", "312131", "311222", "321122", "321221", "312212", "322112", "322211",
        "212123", "212321", "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
        "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121", "313121", "211331",
        "231131", "213113", "213311", "213131", "311123", "311321", "331121", "312113", "312311", "332111",
        "314111", "221411", "431111", "111224", "111422", "121124", "121421", "141122", "141221", "112214",
        "112412", "122114", "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
        "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112", "421211", "212141",
        "214121", "412121", "111143", "111341", "131141", "114113", "114311", "411113", "411311", "113141",
        "114131", "311141", "411131", "211412", "211214", "211232", "2331112",
    ];

    private const int StartB = 104;
    private const int StartC = 105;
    private const int CodeB = 100;
    private const int CodeC = 99;
    private const int Stop = 106;

    /// <summary>前後の余白（クワイエットゾーン。規格の最小は10モジュール）</summary>
    private const int QuietZone = 10;

    /// <summary>1モジュールの幅（CSSのpx。1.5px≒0.4mm。印刷でかすれにくく、一般のリーダーで読める太さ）</summary>
    private const double ModuleWidth = 1.5;

    /// <summary>バーコードのSVGマークアップを生成する（スタート・チェックキャラクタ・ストップは自動付与）</summary>
    public static string ToSvg(string text, int height = 48)
    {
        var normalized = Normalize(text);
        var modules = Encode(normalized);
        var total = modules.Sum() + QuietZone * 2;

        var bars = new StringBuilder();
        var x = QuietZone;
        for (var i = 0; i < modules.Count; i++)
        {
            // 偶数インデックスがバー（黒）、奇数がスペース
            if (i % 2 == 0)
            {
                bars.Append($"<rect x=\"{x}\" y=\"0\" width=\"{modules[i]}\" height=\"{height}\"/>");
            }
            x += modules[i];
        }

        var width = (total * ModuleWidth).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" " +
               $"viewBox=\"0 0 {total} {height}\" preserveAspectRatio=\"none\" shape-rendering=\"crispEdges\" " +
               $"role=\"img\" aria-label=\"{System.Net.WebUtility.HtmlEncode(normalized)}\"><g fill=\"#000\">{bars}</g></svg>";
    }

    /// <summary>
    /// 置き換えずにそのまま表せるか。表せない文字は '-' になり、読み取っても元のコードと一致しないので、
    /// マスタのラベル（Pages/Print/MasterLabels）は印刷の前に確かめる
    /// </summary>
    public static bool CanEncode(string text) => Normalize(text) == text;

    /// <summary>シンボル値の並び（スタート〜チェックキャラクタ。ストップは含めない）。テストで規格どおりかを確かめるために公開する</summary>
    public static IReadOnlyList<int> Symbols(string text)
    {
        var s = Normalize(text);
        var values = new List<int>();
        char? set = null;

        void Use(char target)
        {
            if (set == target) return;
            values.Add(set is null ? (target == 'C' ? StartC : StartB) : (target == 'C' ? CodeC : CodeB));
            set = target;
        }

        var i = 0;
        while (i < s.Length)
        {
            var run = DigitRun(s, i);
            var atEdge = i == 0 || i + run == s.Length;
            var useC = (run >= 4 && (atEdge || run >= 6)) || (run >= 2 && run == s.Length);
            if (useC)
            {
                // 奇数桁は先頭の1桁をBで出し、残りを2桁ずつCで出す
                if (run % 2 == 1)
                {
                    Use('B');
                    values.Add(s[i] - 32);
                    i++;
                    run--;
                }
                Use('C');
                for (; run > 0; run -= 2, i += 2)
                {
                    values.Add((s[i] - '0') * 10 + (s[i + 1] - '0'));
                }
            }
            else
            {
                Use('B');
                values.Add(s[i] - 32);
                i++;
            }
        }
        if (set is null)
        {
            Use('B'); // 空文字でもスタートだけは置く
        }

        var checksum = values[0];
        for (var k = 1; k < values.Count; k++)
        {
            checksum += values[k] * k;
        }
        values.Add(checksum % 103);
        return values;
    }

    private static List<int> Encode(string normalized)
    {
        var modules = new List<int>();
        foreach (var value in Symbols(normalized).Append(Stop))
        {
            modules.AddRange(Patterns[value].Select(c => c - '0'));
        }
        return modules;
    }

    private static int DigitRun(string s, int start)
    {
        var end = start;
        while (end < s.Length && char.IsAsciiDigit(s[end])) end++;
        return end - start;
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            builder.Append(ch is >= ' ' and <= '~' ? ch : '-');
        }
        return builder.ToString();
    }
}
