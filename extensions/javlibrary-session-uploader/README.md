# HomeAvServer JavLibrary 会话助手

Chrome MV3 扩展。它只读取 `.javlibrary.com` 的 Cookie 和当前 Chrome 的真实 User-Agent，上传到 HomeAvServer 的 `/api/javlibrary/session`。

## 安装

1. 在 HomeAV Next 配置中心「抓取与爬虫」下载扩展 zip，或点击「准备本地文件夹」。
2. 打开 `chrome://extensions/`，启用「开发者模式」。
3. 点击「加载已解压的扩展程序」，选择 `javlibrary-session-uploader` 文件夹。
4. 核对扩展选项里的服务器地址；如 HomeAvServer 启用了访问令牌，填写同一个 `X-Auth-Token`。

## 工作方式

- 扩展监听 `javlibrary.com` Cookie 变化，检测到 `cf_clearance` 后自动上传。
- 同时兼容普通 Cookie 与 Chrome CHIPS 分区 Cookie（按 `https://javlibrary.com` / `https://www.javlibrary.com` 作为 `topLevelSite` 查询）。
- 默认每 5 分钟检查并同步一次。
- 另每 30 秒轻量查询一次服务端 `refreshRequested`；HomeAV 直连出现 403/Challenge 后会写刷新请求，扩展无需等到下一个 5 分钟同步周期。Cookie 变化仍立即上传。
- 收到服务端刷新请求时，扩展只删除被拒绝的 `cf_clearance`（保留 over18 等其它站点 Cookie），再用带 cache-bust 参数的后台页面让 Cloudflare 重新签发 clearance，避免把浏览器缓存里的旧 Cookie 当成刷新成功。
- 当前 Chrome 没有有效 Cookie 时，可点击「后台刷新」。扩展会创建一个 `active:false` 的 JavLibrary 标签页，让正常 Chrome 自行处理 Cloudflare，取得新会话后上传并关闭该标签；不会切换当前标签页或抢占焦点。
- 如果 Cloudflare 返回 `Access denied` 或要求人工验证，扩展会停止刷新并提示，不会循环轰炸站点。
- HomeAV 直连遇到 403/Challenge 会清掉 Redis 会话；扩展下一次检查发现无会话后会触发后台刷新。
