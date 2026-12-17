# HomeAvServer 115 Session Uploader（Chrome MV3 扩展）

作用：读取 Chrome 里已登录的 115 Cookie（`chrome.cookies`，可读 HttpOnly），定时 POST 到 HomeAvServer 的 `/api/d115/session`，写入共享 Redis（`d115:cookie` / `d115:useragent` / `d115:updated`）。

## 安装步骤

1. 在 HomeAvServer 门户「115 下载」页点击「下载扩展 zip」，解压得到 `115-session-uploader/` 文件夹；或点击「准备本地文件夹」由服务端解压并显示/复制本机路径。
2. 打开 Chrome → 地址栏输入 `chrome://extensions/` → 打开右上角「开发者模式」。
3. 点击「加载已解压的扩展程序」，选择 `115-session-uploader/` 文件夹。
4. 点击扩展图标旁的「详情 → 扩展程序选项」，核对服务器地址（默认 `http://127.0.0.1:3000`，单端口；并行调试按实际端口填写），按需填访问令牌，保存。
5. 在 Chrome 中打开并登录 `https://115.com/`，点扩展选项页「立即上传登录态」或直接点工具栏扩展图标上传一次；之后每 30 分钟自动上传。

说明：本扩展同时处理两类 115 相关任务：
1. 定时上传 115 登录态（cookie/UA）到 HomeAvServer；
2. 定时从 HomeAvServer 拉取「115 批量离线下载」队列批次（一个批次包含多个磁力/HTTP 链接），在 Chrome 已登录的 `clouddownload.115.com` 页面中打开「添加云下载」对话框，一次填入该批次全部链接并提交，然后通过任务数量增量核验结果并回报服务器。
   - 如果 Chrome 没有打开 115 云下载页，扩展会自动在后台创建一个 `clouddownload.115.com/web/` 标签页；
   - 队列消息保存在服务器 Redis `d115:offline:queue`（处理中移到 `d115:offline:processing`），扩展回报结果后即从 `processing` 中删除清理。
