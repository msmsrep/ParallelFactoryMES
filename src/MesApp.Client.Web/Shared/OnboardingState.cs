using System.Net.Http.Json;
using System.Text.Json;
using MesApp.Client.Web.Auth;
using MesApp.Core.Contracts.Onboarding;
using MesApp.Core.Onboarding;
using Microsoft.JSInterop;

namespace MesApp.Client.Web.Shared;

/// <summary>
/// 導入ナビで選んだ機能を持ち、メニューとマスタ管理のタブの出し分けを決める（Spec.md 3.8・6.1。docs-dev/OnboardingTasks.md ONB-03）。
/// <para>
/// 選択は案内であって権限ではないので、未選択のとき・読めなかったときは全部を出す。
/// 画面を移るたびに読まないよう、読めた選択はログアウトするまで持つ。
/// </para>
/// </summary>
public class OnboardingState(HttpClient http, TokenStore tokens, IJSRuntime js)
{
    private OnboardingSelectionResponse? _selection;
    private Task? _loading;

    /// <summary>選択か「すべて表示」が変わったことの通知</summary>
    public event Action? Changed;

    /// <summary>この端末で「すべて表示」にしているか（選択は変えない）</summary>
    public bool ShowAll { get; private set; }

    /// <summary>選ばなかった機能があり、隠せるものがあるか（無ければ「すべて表示」の切り替えも出さない）</summary>
    public bool CanFilter => _selection is { IsSelected: true } selection && selection.Features.Count < OnboardingCatalog.Features.Count;

    /// <summary>いま、選んだ機能だけに絞っているか</summary>
    public bool IsFiltering => CanFilter && !ShowAll;

    public bool ShowsMenu(string path) =>
        !IsFiltering || OnboardingCatalog.AlwaysMenus.Contains(path) || SelectedFeatures.Any(f => f.Menus.Contains(path));

    public bool ShowsMasterTab(string tab) =>
        !IsFiltering || SelectedFeatures.Any(f => f.MasterTabs.Contains(tab));

    private IEnumerable<OnboardingFeature> SelectedFeatures =>
        OnboardingCatalog.Features.Where(f => _selection!.Features.Contains(f.Key));

    /// <summary>まだ読んでいなければ選択を読む。ログアウトしていれば、持っている選択を捨てる</summary>
    public Task EnsureLoadedAsync()
    {
        if (!tokens.IsAuthenticated)
        {
            if (_selection is not null)
            {
                _selection = null;
                Changed?.Invoke();
            }
            return Task.CompletedTask;
        }
        // 初期パスワードのままでは API が403を返す。変更した後のログインで読む
        if (_selection is not null || tokens.User!.MustChangePassword)
        {
            return Task.CompletedTask;
        }
        if (_loading is null or { IsCompleted: true })
        {
            _loading = LoadAsync();
        }
        return _loading;
    }

    /// <summary>保存した・読み直した選択を反映する</summary>
    public void Set(OnboardingSelectionResponse selection)
    {
        _selection = selection;
        Changed?.Invoke();
    }

    public async Task SetShowAllAsync(bool showAll)
    {
        ShowAll = showAll;
        Changed?.Invoke();
        try
        {
            await js.InvokeVoidAsync("mesApp.menu.setShowAll", showAll);
        }
        catch (JSException)
        {
            // 更新前の app.js がブラウザに残っていても、切り替え自体は効かせる（次に開いたときに戻るだけ）
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            ShowAll = await js.InvokeAsync<bool>("mesApp.menu.getShowAll");
        }
        catch (JSException)
        {
            // 同上
        }
        try
        {
            var selection = await http.GetFromJsonAsync<OnboardingSelectionResponse>("api/onboarding/selection");
            // 読んでいる間に保存されていたら、そちらが新しい
            _selection ??= selection;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // 読めなければ全部を出す（メニューを空にしない）
        }
        Changed?.Invoke();
    }
}
