// 页面主世界注入：捕获 115 前端发起的 add_task_urls 请求响应（供隔离世界 content.js 读取诊断）
(function () {
  if (window.__homeav115HookInstalled) return;
  window.__homeav115HookInstalled = true;
  const records = [];
  try { document.documentElement.setAttribute('data-homeav-115-hook', '1'); } catch (e) { /* ignore */ }
  function publish() {
    try {
      document.documentElement.setAttribute('data-homeav-115-net', JSON.stringify(records.slice(-15)));
    } catch (e) { /* ignore */ }
  }
  function record(url, status, body) {
    try {
      records.push({
        url: String(url || '').slice(0, 300),
        status: Number(status) || 0,
        body: String(body || '').slice(0, 1200),
        at: Date.now(),
      });
      publish();
    } catch (e) { /* ignore */ }
  }
  function shouldCapture(url) {
    return /add_task_urls|add_task|task_urls|clouddownload|115\.com/i.test(String(url || ''));
  }
  try {
    const origFetch = window.fetch;
    if (origFetch) {
      window.fetch = function (input, init) {
        const url = typeof input === 'string' ? input : (input && input.url) || '';
        const p = origFetch.apply(this, arguments);
        if (shouldCapture(url)) {
          try {
            p.then((resp) => resp.clone().text().then((t) => record(url, resp.status, t)).catch(() => {}))
              .catch(() => {});
          } catch (e) { /* ignore */ }
        }
        return p;
      };
    }
  } catch (e) { /* ignore */ }
  try {
    const OrigXHR = window.XMLHttpRequest;
    if (OrigXHR) {
      function WrappedXHR() {
        const xhr = new OrigXHR();
        try {
          const open = xhr.open;
          xhr.open = function (method, url) {
            try { xhr.__homeavUrl = url; } catch (e) { /* ignore */ }
            return open.apply(xhr, arguments);
          };
          xhr.addEventListener('load', function () {
            try {
              if (shouldCapture(xhr.__homeavUrl)) record(xhr.__homeavUrl, xhr.status, xhr.responseText);
            } catch (e) { /* ignore */ }
          });
        } catch (e) { /* ignore */ }
        return xhr;
      }
      WrappedXHR.prototype = OrigXHR.prototype;
      WrappedXHR.UNSENT = OrigXHR.UNSENT;
      WrappedXHR.OPENED = OrigXHR.OPENED;
      WrappedXHR.HEADERS_RECEIVED = OrigXHR.HEADERS_RECEIVED;
      WrappedXHR.LOADING = OrigXHR.LOADING;
      WrappedXHR.DONE = OrigXHR.DONE;
      window.XMLHttpRequest = WrappedXHR;
    }
  } catch (e) { /* ignore */ }
  // 允许隔离世界 content.js 触发 MAIN world 里的 React 点击处理器（部分按钮对合成事件不响应）
  document.addEventListener('homeav-115-open', function () {
    try {
      const all = Array.from(document.querySelectorAll('button,a,[role="button"],div,span'));
      const exact = all.filter((el) => (el.textContent || '').trim() === '添加云下载' && el.getBoundingClientRect().width > 0);
      exact.sort((a, b) => (a.textContent || '').length - (b.textContent || '').length);
      const el = exact[0] || all.find((x) => (x.textContent || '').trim().includes('添加云下载') && x.getBoundingClientRect().width > 0);
      if (!el) { document.documentElement.setAttribute('data-homeav-open-result', 'not-found'); return; }
      let node = el;
      let invoked = false;
      for (let i = 0; i < 6 && node; i++) {
        try {
          const key = Object.keys(node).find((k) => k.startsWith('__reactProps$'));
          if (key && node[key]) {
            const props = node[key];
            const handler = props.onClick || props.onMouseDown || props.onPointerDown;
            if (typeof handler === 'function') {
              const evt = {
                target: node, currentTarget: node, bubbles: true, cancelable: true, defaultPrevented: false,
                preventDefault() {}, stopPropagation() {}, persist() {},
                nativeEvent: { stopPropagation() {}, preventDefault() {}, target: node },
              };
              handler(evt);
              invoked = true;
              break;
            }
          }
        } catch (e) { /* ignore */ }
        node = node.parentElement;
      }
      const target = el.closest('button,a,[role="button"]') || el;
      try { target.click(); } catch (e) { /* ignore */ }
      document.documentElement.setAttribute('data-homeav-open-result', invoked ? 'react+click' : 'click');
    } catch (e) {
      try { document.documentElement.setAttribute('data-homeav-open-result', 'error:' + (e && e.message ? e.message : e)); } catch (e2) { /* ignore */ }
    }
  });
})();
