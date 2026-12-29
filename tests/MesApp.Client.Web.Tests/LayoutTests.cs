using System.Net;
using System.Net.Http.Json;
using Bunit;
using Bunit.TestDoubles;
using MesApp.Client.Web.Auth;
using MesApp.Client.Web.Layout;
using MesApp.Client.Web.Shared;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Auth;
using MesApp.Core.Contracts.Onboarding;
using MesApp.Core.Onboarding;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Client.Web.Tests;

/// <summary>
/// MainLayoutの横断的な振る舞い（初期パスワード変更への誘導・画面エラーの受け止め・メニューの出し分け）。
/// どれも全画面に効くため、画面ごとではなくレイアウトで確認する。
/// </summary>
public class LayoutTests : BunitContext
{
    private readonly SelectionHandler _selection = new();

    public LayoutTests()
    {
        // 全画面が文言の訳（L）を注入するため登録しておく（Spec.md 7.9）
        Services.AddLocalization();

        var tokenStore = new TokenStore();
        Services.AddSingleton(tokenStore);

        var stateProvider = new ApiAuthenticationStateProvider(tokenStore);
        Services.AddSingleton(stateProvider);

        // MainLayoutはログアウトでしかAuthServiceを使わないため、通信しないHttpClientで足りる
        Services.AddSingleton(new AuthService(
            new HttpClient(new NeverCalledHandler()) { BaseAddress = new Uri("http://localhost/") },
            tokenStore, stateProvider));

        // ヘッダーの<AuthorizeView>を描画するために認証済みにしておく（本題は認可ではない）
        _authorization = AddAuthorization();
        _authorization.SetAuthorized("作業者1");

        // メニューが、導入ナビで選んだ機能を読む
        Services.AddSingleton(sp => new OnboardingState(
            new HttpClient(_selection) { BaseAddress = new Uri("http://localhost/") }, tokenStore, JSInterop.JSRuntime));
        JSInterop.Setup<bool>("mesApp.menu.getShowAll").SetResult(false);
        JSInterop.SetupVoid("mesApp.menu.setShowAll", _ => true).SetVoidResult();

        // 明るさ・テーマカラーの切替（ThemeSelector）が保存済みの選択を読む
        JSInterop.Setup<string?>("mesAppTheme.get").SetResult("dark");
        JSInterop.SetupVoid("mesAppTheme.set", _ => true).SetVoidResult();
        JSInterop.Setup<string?>("mesAppTheme.getColor").SetResult("blue");
        JSInterop.SetupVoid("mesAppTheme.setColor", _ => true).SetVoidResult();
    }

    private readonly BunitAuthorizationContext _authorization;

    private TokenStore Tokens => Services.GetRequiredService<TokenStore>();
    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    [Fact]
    public void 初期パスワードのままならパスワード変更画面へ移動する()
    {
        Tokens.Set("token", NewUser(mustChangePassword: true));

        Render<MainLayout>(p => p.Add(l => l.Body, BuildContent("本文")));

        Assert.EndsWith("/change-password", Navigation.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void 明るさとテーマカラーは保存済みの選択を示し切り替えても再読込しない()
    {
        Tokens.Set("token", NewUser(mustChangePassword: false));
        var before = Navigation.Uri;
        var component = Render<MainLayout>(p => p.Add(l => l.Body, BuildContent("本文")));
        var selector = component.FindComponent<ThemeSelector>();
        Assert.Equal(["dark", "blue"], selector.FindAll("select").Select(s => s.GetAttribute("value")));

        selector.FindAll("select")[0].Change("auto");
        selector.FindAll("select")[1].Change("gray");

        Assert.Equal("auto", JSInterop.VerifyInvoke("mesAppTheme.set").Arguments.Single());
        Assert.Equal("gray", JSInterop.VerifyInvoke("mesAppTheme.setColor").Arguments.Single());
        // 再読込すると入力中の内容が消える
        Assert.Equal(before, Navigation.Uri);
        Assert.Empty(Services.GetRequiredService<BunitNavigationManager>().History);
    }

    [Fact]
    public void パスワード変更済みなら移動しない()
    {
        Tokens.Set("token", NewUser(mustChangePassword: false));
        var before = Navigation.Uri;

        var component = Render<MainLayout>(p => p.Add(l => l.Body, BuildContent("本文")));

        Assert.Equal(before, Navigation.Uri);
        Assert.Contains("本文", component.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void パスワード変更画面にいるときは移動を繰り返さない()
    {
        Tokens.Set("token", NewUser(mustChangePassword: true));
        Navigation.NavigateTo("change-password");

        Render<MainLayout>(p => p.Add(l => l.Body, BuildContent("本文")));

        Assert.EndsWith("/change-password", Navigation.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void 画面の読み込みが失敗してもレイアウトはエラー表示に切り替わる()
    {
        Tokens.Set("token", NewUser(mustChangePassword: false));

        var component = Render<MainLayout>(p => p.Add(l => l.Body, builder =>
        {
            builder.OpenComponent<ThrowingComponent>(0);
            builder.CloseComponent();
        }));

        Assert.Contains("画面の読み込みに失敗しました", component.Markup, StringComparison.Ordinal);
        Assert.Contains("再試行", component.Markup, StringComparison.Ordinal);
    }

    // ---- メニューの出し分け（Spec.md 3.8・6.1。docs-dev/OnboardingTasks.md ONB-03）----

    [Fact]
    public void 機能が未選択ならメニューは全部出てどれも機能か常に出すに属する()
    {
        var component = RenderMenu();

        // 画面を足してメニューに載せたら、OnboardingCatalog と NavMenuLabels にも足す
        Assert.Equal(AllMenus.Order(), Menus(component).Order());
        Assert.All(component.FindAll("a"), a => Assert.NotEqual(a.GetAttribute("href"), a.TextContent));
        Assert.Empty(component.FindAll("button"));
    }

    [Fact]
    public void 選んだ機能のメニューだけを出しすべて表示で戻せる()
    {
        _selection.Response = new(true, [OnboardingCatalog.Base]);
        var component = RenderMenu();

        var expected = OnboardingCatalog.AlwaysMenus.Concat(OnboardingCatalog.Features.Single(f => f.Key == OnboardingCatalog.Base).Menus);
        Assert.Equal(expected.Order(), Menus(component).Order());
        // 項目の無くなった見出しは出さない（最後の1つは「すべて表示」のボタン）
        Assert.Equal(["生産・製造実行", "管理", "すべて表示"], component.FindAll(".nav-group").Select(x => x.TextContent.Trim()));

        component.Find("button").Click();
        Assert.Equal(AllMenus.Order(), Menus(component).Order());
        Assert.Equal(true, JSInterop.VerifyInvoke("mesApp.menu.setShowAll").Arguments.Single());

        component.Find("button").Click();
        Assert.Equal(expected.Order(), Menus(component).Order());
    }

    [Fact]
    public void 選んだ機能のメニューでもロールの出し分けは変わらない()
    {
        _selection.Response = new(true, [OnboardingCatalog.Base, OnboardingCatalog.Integration]);
        var component = RenderMenu(isAdministrator: false);

        Assert.Contains("actual-csv", Menus(component));
        Assert.Empty(Menus(component).Intersect(["audit-logs", "folder-link", "api-keys", "webhooks"]));
    }

    [Fact]
    public void 選択が変わると読み直さなくてもメニューに反映する()
    {
        _selection.Response = new(true, [OnboardingCatalog.Base]);
        var component = RenderMenu();
        Assert.DoesNotContain("dispatch", Menus(component));

        Services.GetRequiredService<OnboardingState>().Set(new(true, [OnboardingCatalog.Base, OnboardingCatalog.Dispatch]));

        component.WaitForAssertion(() => Assert.Contains("dispatch", Menus(component)));
        Assert.Equal(1, _selection.Calls);
    }

    [Fact]
    public void 選択を読めなければメニューは全部出る()
    {
        _selection.Response = null;

        Assert.Equal(AllMenus.Order(), Menus(RenderMenu()).Order());
    }

    [Fact]
    public async Task 選択は読めたら画面を移っても読み直さずログアウトで捨てる()
    {
        _selection.Response = new(true, [OnboardingCatalog.Base]);
        RenderMenu();
        RenderMenu();
        var state = Services.GetRequiredService<OnboardingState>();
        await state.EnsureLoadedAsync();
        Assert.Equal(1, _selection.Calls);
        Assert.True(state.IsFiltering);

        Tokens.Clear();
        await state.EnsureLoadedAsync();
        Assert.False(state.IsFiltering);
        Assert.Equal(1, _selection.Calls);
    }

    private static IEnumerable<string> AllMenus =>
        OnboardingCatalog.AlwaysMenus.Concat(OnboardingCatalog.Features.SelectMany(f => f.Menus)).Distinct();

    private static List<string> Menus(IRenderedComponent<NavMenu> component) =>
        [.. component.FindAll("a").Select(a => a.GetAttribute("href")!)];

    private IRenderedComponent<NavMenu> RenderMenu(bool isAdministrator = true)
    {
        Tokens.Set("token", NewUser(mustChangePassword: false));
        if (isAdministrator)
        {
            _authorization.SetRoles(MesRoleGroups.UserAdmin.Split(','));
        }
        return Render<NavMenu>();
    }

    private static UserInfo NewUser(bool mustChangePassword) =>
        new("id-1", "worker1", "作業者1", ["Operator"], mustChangePassword);

    private static RenderFragment BuildContent(string text) => builder => builder.AddContent(0, text);

    /// <summary>画面の読み込み失敗（GETの例外）を模したコンポーネント</summary>
    private sealed class ThrowingComponent : ComponentBase
    {
        protected override void OnInitialized() =>
            throw new HttpRequestException("読み込みに失敗しました");
    }

    /// <summary>選んだ機能を返すHTTPハンドラ（null なら通信の失敗）</summary>
    internal sealed class SelectionHandler : HttpMessageHandler
    {
        public OnboardingSelectionResponse? Response { get; set; } = new(false, []);
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Response is null
                ? throw new HttpRequestException("通信に失敗しました")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Response) });
        }
    }

    /// <summary>呼ばれない想定のHTTPハンドラ（呼ばれたらテストを落とす）</summary>
    private sealed class NeverCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("このテストではAPIを呼ばない想定です。");
    }
}
