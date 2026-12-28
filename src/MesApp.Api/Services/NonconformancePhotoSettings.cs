using System.Globalization;

namespace MesApp.Api.Services;

/// <summary>
/// 不適合の写真の上限（Spec.md 3.3。B-40-30-02）。設定 <c>NonconformancePhotos</c> を起動時に一度だけ読む（変更には再起動が要る）。
/// </summary>
/// <remarks>
/// 写真はDBに保存するので、既定は小さくしておく。使えない値は既定へ落として警告する
/// （例外にすると起動は成功して不適合の画面だけ失敗し、原因にたどり着きにくい。帳票の印字設定と同じ扱い）。
/// 上限を下げても、保存済みの写真には触らない。
/// </remarks>
public class NonconformancePhotoSettings
{
    public const string MaxCountKey = "NonconformancePhotos:MaxCount";
    public const string MaxSizeMBKey = "NonconformancePhotos:MaxSizeMB";

    public const int DefaultMaxCount = 5;
    public const int DefaultMaxSizeMB = 2;

    /// <summary>設定できる枚数の上限</summary>
    public const int MaxCountLimit = 50;

    /// <summary>設定できるサイズの上限（MB）。1枚を丸ごとメモリに読むので、際限なく上げさせない</summary>
    public const int MaxSizeMBLimit = 20;

    /// <summary>multipart の区切りやヘッダの分として、要求全体で写真より多く許す量</summary>
    public const int RequestOverheadBytes = 64 * 1024;

    /// <summary>設定に関係なく受け付けない要求の大きさ（属性に書くので定数にする）</summary>
    public const long MaxRequestBytes = MaxSizeMBLimit * 1024L * 1024L + RequestOverheadBytes;

    public NonconformancePhotoSettings(IConfiguration configuration, ILogger<NonconformancePhotoSettings> logger)
    {
        MaxCount = Resolve(configuration, MaxCountKey, DefaultMaxCount, MaxCountLimit, logger);
        MaxSizeMB = Resolve(configuration, MaxSizeMBKey, DefaultMaxSizeMB, MaxSizeMBLimit, logger);
    }

    /// <summary>不適合1件に付けられる枚数</summary>
    public int MaxCount { get; }

    /// <summary>1枚の大きさの上限（MB）</summary>
    public int MaxSizeMB { get; }

    public int MaxSizeBytes => MaxSizeMB * 1024 * 1024;

    private static int Resolve(IConfiguration configuration, string key, int defaultValue, int limit, ILogger logger)
    {
        // GetValue<int> は数値でない値で例外になるので、文字列で受けて自分で確かめる
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= limit)
        {
            return value;
        }
        logger.LogWarning("{Key} の値 '{Value}' は使えないため {Default} を使います（1〜{Limit} の整数）。", key, raw, defaultValue, limit);
        return defaultValue;
    }
}
