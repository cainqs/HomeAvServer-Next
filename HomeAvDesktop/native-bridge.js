/*
 * HomeAvServer Desktop WebView shell — shared JS bridge.
 * Injected at document start by both the macOS (WKWebView) and Windows (WebView2) shells.
 * It exposes window.homeAvNative only when running inside one of the desktop shells;
 * the normal web portal in a regular browser sees nothing.
 */
(function () {
  if (window.homeAvNative) return;
  var wk = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.homeav;
  var wv2 = window.chrome && window.chrome.webview && window.chrome.webview.postMessage;
  if (!wk && !wv2) return;

  // 主窗口与独立 Spotlight 面板各自注入一份桥；随机起点避免两边的请求 id 相撞。
  var seq = Math.floor(Math.random() * 1000000000);
  var pending = new Map();

  function resolveReply(msg) {
    if (!msg || typeof msg !== 'object') return;
    var entry = pending.get(msg.id);
    if (!entry) return;
    pending.delete(msg.id);
    if (msg.ok) entry.resolve(msg.result);
    else entry.reject(new Error(msg.error || 'native bridge error'));
  }

  // macOS WKWebView host calls this from evaluateJavaScript.
  window.__homeavNativeReply = resolveReply;

  if (wv2) {
    window.chrome.webview.addEventListener('message', function (event) {
      var data = event.data;
      if (typeof data === 'string') {
        try { data = JSON.parse(data); } catch (e) { return; }
      }
      resolveReply(data);
    });
  }

  function send(method, params) {
    return new Promise(function (resolve, reject) {
      var id = ++seq;
      pending.set(id, { resolve: resolve, reject: reject });
      var payload = { id: id, method: method, params: params || {} };
      try {
        if (wk) {
          wk.postMessage(payload);
        } else {
          window.chrome.webview.postMessage(payload);
        }
      } catch (e) {
        pending.delete(id);
        reject(e);
      }
    });
  }

  window.homeAvNative = {
    isNative: true,
    platform: wk ? 'macos' : 'windows',
    send: send,
    getConfig: function () { return send('getConfig', {}); },
    saveConfig: function (cfg) { return send('saveConfig', cfg || {}); },
    getStatus: function () { return send('getStatus', {}); },
    startService: function () { return send('startService', {}); },
    stopService: function () { return send('stopService', {}); },
    restartService: function () { return send('restartService', {}); },
    reconnect: function () { return send('reconnect', {}); },
    quit: function () { return send('quit', {}); },
    openExternal: function (url) { return send('openExternal', { url: url }); },
    openLogs: function () { return send('openLogs', {}); },
    reload: function () { return send('reload', {}); },
    showWindow: function () { return send('showWindow', {}); },
    prepareExtension: function () { return send('prepareExtension', {}); },
    openChromeExtensions: function () { return send('openChromeExtensions', {}); },
    deleteFiles: function (paths) { return send('deleteFiles', { paths: paths }); },
    openLocalPlaylist: function (paths) { return send('openLocalPlaylist', { paths: paths }); },
    getLocalService: function () { return send('getLocalService', {}); },
    pickFolder: function (opts) { return send('pickFolder', opts || {}); },
    minimizeWindow: function () { return send('minimizeWindow', {}); },
    hideSpotlight: function () {
      // 独立 Spotlight 面板关闭：fire-and-forget，避免回复被发往主窗口。
      try {
        if (wk) wk.postMessage({ id: 0, method: 'hideSpotlight', params: {} });
        else wv2.postMessage({ id: 0, method: 'hideSpotlight', params: {} });
      } catch (e) { /* ignore */ }
      return Promise.resolve(true);
    },
    resizeSpotlight: function (height) {
      // 保持面板顶部不动，仅按网页内容调整底部高度。
      try {
        if (wk) wk.postMessage({ id: 0, method: 'resizeSpotlight', params: { height: height } });
        else wv2.postMessage({ id: 0, method: 'resizeSpotlight', params: { height: height } });
      } catch (e) { /* ignore */ }
      return Promise.resolve(true);
    },
    playLocalPath: function (path) { return send('playLocalPath', { path: path }); },
    playLocalPaths: function (paths) { return send('playLocalPaths', { paths: paths || [] }); }
  };
})();
