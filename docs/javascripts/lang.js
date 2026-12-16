// 按浏览器语言选文档语言：浏览器的语言列表里没有中文、且访客没有手动选过语言时，跳到同一页的英文版（/en/...）。
// 手动点过页头的语言切换后记下选择（localStorage），以后不再自动跳。
// Picks the docs language by the browser's: a visitor whose browser lists no Chinese and who never chose a language by
// hand goes to the same page's English version (/en/...). A choice made with the header's language switch is remembered.
(function () {
  var KEY = 'kksrt-lang';
  try {
    document.addEventListener('click', function (e) {
      var a = e.target && e.target.closest ? e.target.closest('a[hreflang]') : null;
      if (a) localStorage.setItem(KEY, a.getAttribute('hreflang'));
    }, true);
    var path = location.pathname;
    if (/^\/en(\/|$)/.test(path) || localStorage.getItem(KEY)) return;
    var langs = navigator.languages && navigator.languages.length ? navigator.languages : [navigator.language || ''];
    for (var i = 0; i < langs.length; i++) if (/^zh/i.test(langs[i])) return;
    location.replace('/en' + path + location.search + location.hash);
  } catch (err) { /* storage blocked: stay on this page */ }
})();
