// ==UserScript==
// @name         FluxDown 极速下载接管助手 (Alt + 左键点击任意链接)
// @namespace    https://fluxdown.local/
// @version      2.0.0
// @description  按住 Alt 点击网页任意下载链接，自动携带当前页面 Referer 投递至 FluxDown 64 线程引擎（若未运行则通过 fluxdown:// 协议唤醒）
// @match        *://*/*
// @grant        none
// ==/UserScript==

(function () {
  'use strict';
  document.addEventListener('click', function (e) {
    if (!e.altKey) return;
    var anchor = e.target && e.target.closest ? e.target.closest('a[href]') : null;
    if (!anchor || !/^https?:\/\//i.test(anchor.href)) return;
    e.preventDefault();
    e.stopPropagation();

    fetch('http://127.0.0.1:19820/api/v1/tasks', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        url: anchor.href,
        referer: window.location.href,
        source: '浏览器接管',
        show_window: true
      })
    }).catch(function () {
      window.location.href = 'fluxdown://download?url=' +
        encodeURIComponent(anchor.href) +
        '&referer=' + encodeURIComponent(window.location.href);
    });
  }, true);
})();
