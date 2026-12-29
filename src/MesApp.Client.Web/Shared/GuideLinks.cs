using System.Globalization;
using MesApp.Core.Constants;

namespace MesApp.Client.Web.Shared;

/// <summary>ユーザーガイド（公開サイト）への URL。表示言語に合わせて日本語版・英語版を分ける（Spec.md 7.9）</summary>
public static class GuideLinks
{
    private const string BaseUrl = "https://msmsrep.github.io/ParallelFactoryMES/";

    /// <param name="page">章（日英で同じ。例 <c>masters.html#bop</c>）。省けば先頭のページ</param>
    public static string Of(string page = "") =>
        (MesCultures.Resolve(CultureInfo.CurrentUICulture.Name) == MesCultures.English ? BaseUrl + "en/" : BaseUrl) + page;
}
