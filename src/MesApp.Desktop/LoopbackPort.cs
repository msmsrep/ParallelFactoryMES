using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MesApp.Infrastructure;

namespace MesApp.Desktop;

/// <summary>
/// 待受に使うポート（Spec.md 7.8）。前回のポートを覚えておき、空いていれば同じポートを使う。
/// 画面の設定（表示言語・明るさ・テーマカラー）は localStorage に保存され、保存先はポートを含むURLごとに分かれるため、
/// 毎回違うポートで起動すると選択が消えてしまう。
/// </summary>
internal static class LoopbackPort
{
    private static string FilePath => Path.Combine(MesAppDataDirectory.Current, "desktop-port.txt");

    /// <summary>前回のポート。覚えていない・ほかで使用中なら 0（OSに空きポートを選ばせる）</summary>
    public static int Choose()
    {
        try
        {
            if (!File.Exists(FilePath)
                || !int.TryParse(File.ReadAllText(FilePath), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is < 1024 or > IPEndPoint.MaxPort)
            {
                return 0;
            }

            // 実際に開いてみて確かめる（使用中のまま渡すとKestrelの起動ごと失敗する）
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return port;
        }
        catch (Exception ex)
        {
            // 設定の保持のために起動を止めない
            StartupLog.Write($"前回のポートは使えないため、空きポートを選びます: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 使ったポートを覚える。前回のポートが使えなかったときも新しいほうに替える
    /// （元のポートをほかのアプリが使い続けていても、次回からは設定が残るように）
    /// </summary>
    public static void Remember(string address)
    {
        try
        {
            File.WriteAllText(FilePath, new Uri(address).Port.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            StartupLog.Write($"ポートを保存できませんでした: {ex.Message}");
        }
    }
}
