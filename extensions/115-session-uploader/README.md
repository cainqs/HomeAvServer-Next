# HomeAvServer 115 Session Uploader（Chrome MV3 扩展）

作用：读取 Chrome 里已登录的 115 Cookie（`chrome.cookies`，可读 HttpOnly），定时 POST 到 HomeAvServer 的 `/api/d115/session`，写入共享 Redis（`d115:cookie` / `d115:useragent` / `d115:updated`）。

## 安装步骤

1. 在 HomeAvServer 门户「115 下载」页点击「下载扩展 zip」，解压得到 `115-session-uploader/` 文件夹；或点击「准备本地文件夹」由服务端解压并显示/复制本机路径。
2. 打开 Chrome → 地址栏输入 `chrome://extensions/` → 打开右上角「开发者模式」。
3. 点击「加载已解压的扩展程序」，选择 `115-session-uploader/` 文件夹。
4. 点击扩展图标旁的「详情 → 扩展程序选项」，核对服务器地址（默认 `http://127.0.0.1:3000`，单端口；并行调试按实际端口填写），按需填访问令牌，保存。
5. 在 Chrome 中打开并登录 `https://115.com/`，点扩展选项页「立即上传登录态」或直接点工具栏扩展图标上传一次；之后每 30 分钟自动上传。

说明：本扩展只负责上传 115 登录态（cookie/UA）；Next 当前版本不提供添加 115 离线下载任务的功能，只读浏览/搜索 115 网盘文件信息与离线任务列表。
