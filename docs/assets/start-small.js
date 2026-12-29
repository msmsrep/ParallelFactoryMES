/* 「小さく始める導入」（_includes/start-small.html）で、選んだ機能の手順だけに絞る。
   選択は ?features=base,materials で受け取り、変えるたびに URL へ書き戻す（アプリの導入ナビからも同じ形で開く）。
   知らないキーは無視する（アプリとガイドの版が違っても開けるように） */
(function () {
  var root = document.getElementById('start-small');
  if (!root) return;
  var boxes = Array.prototype.slice.call(root.querySelectorAll('input[type=checkbox]'));
  var presets = Array.prototype.slice.call(root.querySelectorAll('[data-preset]'));
  var langLink = document.querySelector('.lang-link');
  var langUrl = langLink && langLink.getAttribute('href');

  // 必須の機能（変えられないチェック）は、指定に無くても選んだままにする
  function select(keys) {
    boxes.forEach(function (b) { b.checked = b.disabled || keys.indexOf(b.value) >= 0; });
  }
  function selected() {
    return boxes.filter(function (b) { return b.checked; }).map(function (b) { return b.value; });
  }
  function apply() {
    var keys = selected();
    root.querySelectorAll('[data-features]').forEach(function (el) {
      el.hidden = !el.getAttribute('data-features').split(',').some(function (k) { return keys.indexOf(k) >= 0; });
    });
    presets.forEach(function (p) {
      p.setAttribute('aria-pressed', String(p.getAttribute('data-preset') === keys.join(',')));
    });
    // 言語を切り替えても選択を引き継ぐ
    if (langLink) langLink.setAttribute('href', langUrl + '?features=' + keys.join(','));
  }
  function changed() {
    apply();
    history.replaceState(null, '', '?features=' + selected().join(',') + location.hash);
  }

  select((new URLSearchParams(location.search).get('features') || '').split(','));
  apply();
  root.querySelector('.picker').hidden = false;
  boxes.forEach(function (b) { b.addEventListener('change', changed); });
  presets.forEach(function (p) {
    p.addEventListener('click', function () { select(p.getAttribute('data-preset').split(',')); changed(); });
  });
})();
