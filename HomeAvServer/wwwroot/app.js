// app.js — AvPlayer Web UI 客户端逻辑
(function () {
  'use strict';

  // ── 状态 ──────────────────────────────────────────
  let videos = [];
  let folders = [];
  let currentFolder = null; // null = 全部
  let currentVideoId = null;

  // 分页状态
  let currentPage = 1;
  const pageSize = 100;
  let totalPages = 1;
  let totalVideos = 0;

  // 随机播放列表
  let randomPlaylist = [];

  // 搜索状态
  let searchResults = [];
  let isSearching = false;
  let searchQuery = '';

  // 文件大小过滤（字节）
  const MIN_SIZE_FILTER = 500 * 1024 * 1024; // 500MB
  let sizeFilterEnabled = false;

  // ── DOM 引用 ──────────────────────────────────────
  const $ = (sel) => document.querySelector(sel);
  const $$ = (sel) => document.querySelectorAll(sel);

  const folderTabs = $('#folderTabs');
  const videoGrid = $('#videoGrid');
  const emptyState = $('#emptyState');
  const statsBar = $('#statsBar');
  const playerOverlay = $('#playerOverlay');
  const videoPlayer = $('#videoPlayer');
  const playerTitle = $('#playerTitle');
  const playerFolderBadge = $('#playerFolderBadge');
  const toast = $('#toast');
  const lanUrl = $('#lanUrl');
  const pagination = $('#pagination');
  const searchInput = $('#searchInput');
  const btnSearch = $('#btnSearch');
  const btnClearSearch = $('#btnClearSearch');
  const searchInfo = $('#searchInfo');
  const btnSizeFilter = $('#btnSizeFilter');

  // ── 显示 LAN URL ──────────────────────────────────
  lanUrl.textContent = `🌐 ${window.location.host}`;

  // ── Toast ─────────────────────────────────────────
  let toastTimer;
  function showToast(msg) {
    toast.textContent = msg;
    toast.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toast.classList.remove('show'), 2000);
  }

  // ── 格式化文件大小 ────────────────────────────────
  function formatSize(bytes) {
    if (!bytes) return '?';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let i = 0;
    let size = bytes;
    while (size >= 1024 && i < units.length - 1) { size /= 1024; i++; }
    return `${size.toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
  }

  // ── 加载数据 ──────────────────────────────────────
  async function loadData() {
    try {
      const params = new URLSearchParams();
      if (currentFolder !== null) params.set('folder', currentFolder);
      params.set('page', currentPage);
      params.set('pageSize', pageSize);
      if (sizeFilterEnabled) params.set('minSize', MIN_SIZE_FILTER);

      const [foldersRes, videosRes] = await Promise.all([
        fetch(`/api/folders${sizeFilterEnabled ? '?minSize=' + MIN_SIZE_FILTER : ''}`),
        fetch(`/api/videos?${params.toString()}`)
      ]);
      folders = await foldersRes.json();
      const result = await videosRes.json();
      videos = result.data;
      totalVideos = result.total;
      totalPages = result.totalPages;
      currentPage = result.page;

      console.log('AvPlayer: total videos:', totalVideos, 'page:', currentPage, 'totalPages:', totalPages);
      render();
    } catch (err) {
      console.error('加载失败:', err);
      showToast('⚠ 加载数据失败');
    }
  }

  // ── 搜索 ──────────────────────────────────────────
  async function doSearch() {
    const query = searchInput.value.trim();
    if (!query) {
      clearSearch();
      return;
    }

    searchQuery = query;
    try {
      let url = `/api/search?q=${encodeURIComponent(query)}`;
      if (sizeFilterEnabled) url += `&minSize=${MIN_SIZE_FILTER}`;
      const res = await fetch(url);
      const result = await res.json();
      searchResults = result.data;
      isSearching = true;

      // 检测搜索模式
      const isMulti = /[\n,]/.test(query);
      const idCount = isMulti
        ? query.split(/[\n,]+/).map(s => s.trim()).filter(s => s.length > 0).length
        : 0;

      if (isMulti) {
        searchInfo.textContent = `输入 ${idCount} 个番号，找到 ${searchResults.length} 个`;
      } else {
        searchInfo.textContent = `前缀 "${query}" 匹配 ${searchResults.length} 个视频`;
      }
      searchInfo.style.display = '';
      btnClearSearch.style.display = '';

      render();
      if (searchResults.length === 0) {
        showToast('🔍 未找到匹配的视频');
      }
    } catch (err) {
      console.error('搜索失败:', err);
      showToast('⚠ 搜索失败');
    }
  }

  function clearSearch() {
    searchInput.value = '';
    searchResults = [];
    isSearching = false;
    searchQuery = '';
    searchInfo.style.display = 'none';
    btnClearSearch.style.display = 'none';
    currentPage = 1;
    loadData();
  }

  // ── 渲染 ──────────────────────────────────────────
  function render() {
    if (isSearching) {
      renderSearchResults();
      updateM3uButton();
      return;
    }
    renderFolderTabs();
    renderVideoGrid();
    renderStats();
    renderPagination();
    updateM3uButton();
  }

  function renderFolderTabs() {
    let html = '';
    // 随机播放标签
    if (randomPlaylist.length > 0) {
      html += `<button class="folder-tab random-tab ${currentFolder === 'random' ? 'active' : ''}" data-folder="random">🎲 随机播放<span class="count">(${randomPlaylist.length})</span></button>`;
    }
    html += `<button class="folder-tab ${currentFolder === null ? 'active' : ''}" data-folder="">全部<span class="count">(${totalVideos})</span></button>`;
    for (const f of folders) {
      html += `<button class="folder-tab ${currentFolder === f.index ? 'active' : ''}" data-folder="${f.index}">${escapeHtml(f.label)}<span class="count">(${f.count})</span></button>`;
    }
    folderTabs.innerHTML = html;

    // 绑定点击
    folderTabs.querySelectorAll('.folder-tab').forEach(tab => {
      tab.addEventListener('click', () => {
        const f = tab.dataset.folder;
        if (f === 'random') {
          currentFolder = 'random';
          render();
        } else {
          currentFolder = f === '' ? null : parseInt(f, 10);
          currentPage = 1;
          loadData();
        }
      });
    });
  }

  function renderVideoGrid() {
    // 随机模式：显示随机播放列表
    const displayVideos = currentFolder === 'random' ? randomPlaylist : videos;

    if (displayVideos.length === 0) {
      videoGrid.innerHTML = '';
      emptyState.style.display = 'block';
      pagination.style.display = 'none';
      return;
    }
    emptyState.style.display = 'none';
    pagination.style.display = currentFolder === 'random' ? 'none' : '';

    videoGrid.innerHTML = displayVideos.map(v => `
      <div class="video-card" data-id="${v.id}">
        <div class="card-preview">
          <span class="card-play-icon">▶️</span>
          <span class="card-format-badge">${v.ext.replace('.', '')}</span>
        </div>
        <div class="card-info">
          <div class="card-name" title="${escapeHtml(v.filename)}">${escapeHtml(v.name)}</div>
          <div class="card-meta">
            <span>${formatSize(v.size)}</span>
          </div>
          <div class="card-folder">📁 ${escapeHtml(v.folderLabel)}</div>
        </div>
      </div>
    `).join('');

    // 绑定点击
    videoGrid.querySelectorAll('.video-card').forEach(card => {
      card.addEventListener('click', () => {
        const id = parseInt(card.dataset.id, 10);
        playVideo(id);
      });
    });

    loadCovers(displayVideos);
  }

  // ── 通过番号在 DB 查找 AV，展示封面 / 标题 / 番号 ──
  async function loadCovers(videoList) {
    if (!videoList || videoList.length === 0) return;
    try {
      const ids = videoList.map(v => v.id);
      const res = await fetch('/api/covers', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ids })
      });
      const data = await res.json();
      const results = data.results || {};

      for (const v of videoList) {
        const info = results[v.id];
        if (!info) continue;

        const card = videoGrid.querySelector(`.video-card[data-id="${v.id}"]`);
        if (!card) continue;

        // 封面图
        if (info.cover) {
          const preview = card.querySelector('.card-preview');
          const img = document.createElement('img');
          img.className = 'card-cover';
          img.loading = 'lazy';
          img.src = info.cover;
          img.alt = '';
          img.onerror = () => img.remove();
          preview.insertBefore(img, preview.firstChild);
        }

        // 数据库标题
        if (info.title) {
          const nameEl = card.querySelector('.card-name');
          nameEl.textContent = info.title;
          nameEl.title = info.title;
        }

        // 番号徽标
        if (info.code) {
          const metaEl = card.querySelector('.card-meta');
          const badge = document.createElement('span');
          badge.className = 'card-code';
          badge.textContent = info.code;
          metaEl.insertBefore(badge, metaEl.firstChild);
        }
      }
    } catch (err) {
      console.error('加载封面失败:', err);
    }
  }

  function renderStats() {
    if (currentFolder === 'random') {
      statsBar.textContent = `🎲 随机播放 · ${randomPlaylist.length} 个视频`;
      return;
    }
    const start = (currentPage - 1) * pageSize + 1;
    const end = Math.min(currentPage * pageSize, totalVideos);
    statsBar.textContent = `共 ${totalVideos} 个视频 · 显示 ${start}-${end}`;
  }

  // ── 搜索结果显示 ──────────────────────────────────
  function renderSearchResults() {
    // 隐藏文件夹标签和分页
    folderTabs.innerHTML = '';
    pagination.innerHTML = '';

    statsBar.textContent = `🔍 搜索结果 · ${searchResults.length} 个视频`;

    if (searchResults.length === 0) {
      videoGrid.innerHTML = '';
      emptyState.style.display = 'block';
      emptyState.querySelector('h2').textContent = '未找到匹配的视频';
      emptyState.querySelector('p').textContent = '尝试其他番号前缀或检查输入的番号是否正确';
      return;
    }

    emptyState.style.display = 'none';
    videoGrid.innerHTML = searchResults.map(v => `
      <div class="video-card" data-id="${v.id}">
        <div class="card-preview">
          <span class="card-play-icon">▶️</span>
          <span class="card-format-badge">${v.ext.replace('.', '')}</span>
        </div>
        <div class="card-info">
          <div class="card-name" title="${escapeHtml(v.filename)}">${escapeHtml(v.name)}</div>
          <div class="card-meta">
            <span>${formatSize(v.size)}</span>
          </div>
          <div class="card-folder">📁 ${escapeHtml(v.folderLabel)}</div>
        </div>
      </div>
    `).join('');

    // 绑定点击
    videoGrid.querySelectorAll('.video-card').forEach(card => {
      card.addEventListener('click', () => {
        const id = parseInt(card.dataset.id, 10);
        playSearchVideo(id);
      });
    });

    loadCovers(searchResults);
  }

  // ── 在搜索结果中播放视频 ──────────────────────────
  function playSearchVideo(id) {
    const video = searchResults.find(v => v.id === id);
    if (!video) return;
    currentVideoId = id;
    playerTitle.textContent = video.filename;
    playerFolderBadge.textContent = `📁 ${video.folderLabel}`;
    videoPlayer.src = streamUrl(id);
    videoPlayer.load();
    playerOverlay.classList.add('active');
  }

  // ── 分页控件 ──────────────────────────────────────
  function renderPagination() {
    if (totalPages <= 1) {
      pagination.innerHTML = '';
      return;
    }

    let html = '';

    // 上一页
    html += `<button class="page-btn" data-page="${currentPage - 1}" ${currentPage <= 1 ? 'disabled' : ''}>◀</button>`;

    // 页码按钮
    const maxButtons = 7;
    let startPage, endPage;

    if (totalPages <= maxButtons) {
      startPage = 1;
      endPage = totalPages;
    } else {
      const half = Math.floor(maxButtons / 2);
      startPage = Math.max(1, currentPage - half);
      endPage = Math.min(totalPages, startPage + maxButtons - 1);
      if (endPage - startPage < maxButtons - 1) {
        startPage = Math.max(1, endPage - maxButtons + 1);
      }
    }

    if (startPage > 1) {
      html += `<button class="page-btn" data-page="1">1</button>`;
      if (startPage > 2) html += `<span class="page-info">…</span>`;
    }

    for (let i = startPage; i <= endPage; i++) {
      html += `<button class="page-btn ${i === currentPage ? 'active' : ''}" data-page="${i}">${i}</button>`;
    }

    if (endPage < totalPages) {
      if (endPage < totalPages - 1) html += `<span class="page-info">…</span>`;
      html += `<button class="page-btn" data-page="${totalPages}">${totalPages}</button>`;
    }

    // 下一页
    html += `<button class="page-btn" data-page="${currentPage + 1}" ${currentPage >= totalPages ? 'disabled' : ''}>▶</button>`;

    pagination.innerHTML = html;

    // 绑定点击
    pagination.querySelectorAll('.page-btn:not(:disabled)').forEach(btn => {
      btn.addEventListener('click', () => {
        const p = parseInt(btn.dataset.page, 10);
        if (p >= 1 && p <= totalPages) {
          currentPage = p;
          loadData();
          videoGrid.scrollIntoView({ behavior: 'smooth', block: 'start' });
        }
      });
    });
  }

  // ── 获取 URL 中的 token ──────────────────────────
  const urlParams = new URLSearchParams(window.location.search);
  const urlToken = urlParams.get('token') || '';

  // ── 构建流媒体 URL（自动附加 token）──────────────
  function streamUrl(id) {
    const base = `/stream/${id}`;
    return urlToken ? `${base}?token=${encodeURIComponent(urlToken)}` : base;
  }

  // ── 播放视频 ──────────────────────────────────────
  function playVideo(id) {
    const searchList = currentFolder === 'random' ? randomPlaylist : videos;
    const video = searchList.find(v => v.id === id);
    if (!video) return;
    currentVideoId = id;
    playerTitle.textContent = video.filename;
    playerFolderBadge.textContent = `📁 ${video.folderLabel}`;
    videoPlayer.src = streamUrl(id);
    videoPlayer.load();
    playerOverlay.classList.add('active');
  }

  function closePlayer() {
    playerOverlay.classList.remove('active');
    videoPlayer.pause();
    videoPlayer.src = '';
    currentVideoId = null;
  }

  function playNext() {
    if (currentVideoId === null) return;
    if (isSearching) {
      const idx = searchResults.findIndex(v => v.id === currentVideoId);
      if (idx >= 0 && idx < searchResults.length - 1) {
        playSearchVideo(searchResults[idx + 1].id);
      }
      return;
    }
    if (currentFolder === 'random') {
      const idx = randomPlaylist.findIndex(v => v.id === currentVideoId);
      if (idx >= 0 && idx < randomPlaylist.length - 1) {
        playVideo(randomPlaylist[idx + 1].id);
      }
      return;
    }
    const idx = videos.findIndex(v => v.id === currentVideoId);
    if (idx >= 0 && idx < videos.length - 1) {
      playVideo(videos[idx + 1].id);
    } else if (currentPage < totalPages) {
      // 当前页最后一个视频，自动加载下一页
      currentPage++;
      loadData().then(() => {
        if (videos.length > 0) playVideo(videos[0].id);
      });
    }
  }

  function playPrev() {
    if (currentVideoId === null) return;
    if (isSearching) {
      const idx = searchResults.findIndex(v => v.id === currentVideoId);
      if (idx > 0) {
        playSearchVideo(searchResults[idx - 1].id);
      }
      return;
    }
    if (currentFolder === 'random') {
      const idx = randomPlaylist.findIndex(v => v.id === currentVideoId);
      if (idx > 0) {
        playVideo(randomPlaylist[idx - 1].id);
      }
      return;
    }
    const idx = videos.findIndex(v => v.id === currentVideoId);
    if (idx > 0) {
      playVideo(videos[idx - 1].id);
    }
  }

  // ── M3U ───────────────────────────────────────────
  // 更新 M3U 按钮的 href（根据当前视图动态切换，全部走服务端流式下载）
  function updateM3uButton() {
    let url;
    if (isSearching) {
      url = `/api/playlist/search?q=${encodeURIComponent(searchQuery)}`;
      if (sizeFilterEnabled) url += `&minSize=${MIN_SIZE_FILTER}`;
      btnPlaylist.href = url;
      btnPlaylist.textContent = `⬇ M3U 搜索结果 (${searchResults.length})`;
    } else if (currentFolder === 'random') {
      url = '/api/playlist/random?count=25';
      if (sizeFilterEnabled) url += `&minSize=${MIN_SIZE_FILTER}`;
      btnPlaylist.href = url;
      btnPlaylist.textContent = `⬇ M3U 随机 (${randomPlaylist.length})`;
    } else if (currentFolder !== null && currentFolder !== undefined) {
      url = `/api/playlist?folder=${currentFolder}`;
      if (sizeFilterEnabled) url += `&minSize=${MIN_SIZE_FILTER}`;
      btnPlaylist.href = url;
      const folder = folders.find(f => f.index === currentFolder);
      btnPlaylist.textContent = `⬇ M3U ${folder ? folder.label : '文件夹'}`;
    } else {
      url = '/api/playlist';
      if (sizeFilterEnabled) url += `&minSize=${MIN_SIZE_FILTER}`;
      btnPlaylist.href = url;
      btnPlaylist.textContent = '⬇ M3U 全部';
    }
  }

  function copyM3uUrl(id) {
    const url = `${window.location.origin}/api/playlist/${id}`;
    navigator.clipboard.writeText(url).then(() => {
      showToast('✅ M3U 链接已复制');
    }).catch(() => {
      showToast('⚠ 复制失败，请手动复制');
    });
  }

  // ── 大小过滤切换 ──────────────────────────────────
  btnSizeFilter.addEventListener('click', () => {
    sizeFilterEnabled = !sizeFilterEnabled;
    if (sizeFilterEnabled) {
      btnSizeFilter.classList.add('active');
      btnSizeFilter.textContent = '📏 >500MB ✓';
    } else {
      btnSizeFilter.classList.remove('active');
      btnSizeFilter.textContent = '📏 >500MB';
    }
    currentPage = 1;
    if (isSearching) {
      doSearch();
    } else {
      loadData();
    }
  });

  // ── 搜索事件绑定 ──────────────────────────────────
  btnSearch.addEventListener('click', doSearch);

  btnClearSearch.addEventListener('click', clearSearch);

  // 自动调整 textarea 高度
  searchInput.addEventListener('input', () => {
    searchInput.style.height = 'auto';
    searchInput.style.height = Math.min(searchInput.scrollHeight, 200) + 'px';
  });

  // Enter 键搜索（Ctrl+Enter 换行）
  searchInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' && !e.ctrlKey && !e.shiftKey) {
      e.preventDefault();
      doSearch();
    }
  });

  // ── 事件绑定 ──────────────────────────────────────
  $('#btnRefresh').addEventListener('click', async () => {
    showToast('🔄 正在重新扫描所有文件夹...');
    try {
      await fetch('/api/refresh', { method: 'POST' });
      currentPage = 1;
      await loadData();
      showToast('✅ 扫描完成');
    } catch (err) {
      showToast('⚠ 刷新失败');
    }
  });

  $('#btnRandom').addEventListener('click', async () => {
    try {
      showToast('🎲 正在随机抽取 25 个视频...');
      let randomUrl = '/api/random?count=25';
      if (sizeFilterEnabled) randomUrl += `&minSize=${MIN_SIZE_FILTER}`;
      const res = await fetch(randomUrl);
      const result = await res.json();
      if (result.data.length === 0) {
        showToast('⚠ 没有找到视频');
        return;
      }
      randomPlaylist = result.data;
      currentFolder = 'random';
      render();
      showToast(`🎲 已随机抽取 ${randomPlaylist.length} 个视频`);
    } catch (err) {
      showToast('⚠ 随机抽取失败');
    }
  });

  // M3U 按钮是原生 <a> 链接，updateM3uButton() 动态设置 href，无需 JS 事件

  $('#btnClose').addEventListener('click', closePlayer);
  $('#btnNext').addEventListener('click', playNext);
  $('#btnPrev').addEventListener('click', playPrev);

  $('#btnM3uSingle').addEventListener('click', () => {
    if (currentVideoId !== null) copyM3uUrl(currentVideoId);
  });

  // 弹窗背景点击关闭
  playerOverlay.addEventListener('click', (e) => {
    if (e.target === playerOverlay) closePlayer();
  });

  // 键盘快捷键
  document.addEventListener('keydown', (e) => {
    if (!playerOverlay.classList.contains('active')) return;
    switch (e.key) {
      case 'Escape': closePlayer(); break;
      case 'ArrowRight': playNext(); break;
      case 'ArrowLeft': playPrev(); break;
    }
  });

  // 视频播完自动播下一个
  videoPlayer.addEventListener('ended', playNext);

  // ── HTML 转义 ─────────────────────────────────────
  function escapeHtml(str) {
    const div = document.createElement('div');
    div.textContent = str;
    return div.innerHTML;
  }

  // ── 启动 ──────────────────────────────────────────
  loadData();
})();
