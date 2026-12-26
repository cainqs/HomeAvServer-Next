# macOS NAS 挂载根治方案（重挂载不变盘符）

`mount-smb.sh` + `setup-mount-smb.sh` 把 NAS 共享从 Finder 的 `/Volumes/<SMB_SERVER>-{N}`
（编号随挂载顺序漂移）换成**固定真实挂载点** `~/mnt/{盘符}`，彻底解决「重新挂载后 server 不认盘」。

> 部署机：部署机 Mac（`<user>`）。以下 `<SMB_SERVER>`、`$HOME` 均为该机值，换机器需调整。

## 0. 新 Mac 部署 Runbook（从零挂载，2026-12 版）

> 目标：新 Mac 上把 NAS 共享挂到固定路径 `~/mnt/{盘符}` 并常年自愈。**改 `<SMB_SERVER>` / `<user>` / `$HOME` 为本机值。**

### 0.1 唯一前置：账号要「域 + 裸名」，密码在钥匙串（事故重灾区）

> **2026-12-05 最终结论**：这个 NAS 是**域账号**，SMB 鉴权必须带**域 `<domain>`**。
> 无域裸账号 `//user@host` 一律 `Authentication error (rc77)`——这正是之前反复「挂不上」的真凶，
> 而不是密码错。Finder 能连是因为它自动带域；命令行 `mount_smbfs` 不会，必须手动写域。

正确的挂载 URL 形式是：`//<domain>;<user>:密码@<NAS>/<盘>`（`域名;裸账号:密码`）。

关键规则：
- **域 + 裸账号**：域 `<domain>`，用户名裸 `<user>`（**不是** `<user>@<domain>` 整个塞进 URL——`mount_smbfs` 会把 `@` 当 `user@host` 分隔，报 rc68）。
- **密码从钥匙串读取、脚本自动拼入 URL**（`mount-smb.sh` 已实现）：域账号下 `mount_smbfs` 无法自动匹配钥匙串，所以脚本用 `security find-internet-password -w` 读出密码、拼进 `域名;裸账号:密码` 形式。密码只短暂出现在 mount 进程参数里（单用户机器可接受），不落文件、不进日志。
- **钥匙串里要有一条密码正确的裸账号条目**。改过 NAS/域账号密码后，最省事是跑 `scripts/fix-smb-creds.sh`（把 Finder 那条 UPN 的正确密码同步给裸账号），再 `kickstart` 重挂。
- 确认/修密码条目（不打印明文）：
  ```bash
  security find-internet-password -s <SMB_SERVER> -a user          # 有 "acct" 即有
  bash scripts/fix-smb-creds.sh                                           # 一键从 UPN 同步密码到裸账号
  ```
- 覆盖变量（脚本内）：`SMB_DOMAIN`（默认 `<domain>`）、`SMB_USER`（裸名）、`SMB_UPN`（查密码回退）。

### 0.2 一键安装

```bash
# 从仓库拷 scripts/mount-smb.sh + setup-mount-smb.sh，然后：
sudo -E bash scripts/setup-mount-smb.sh
```
- 脚本做：换真实挂载点（去掉旧符号链接）→ 装 LaunchAgent（ProgramArguments 直接指向项目 `scripts/mount-smb.sh`） → 加载并轮询等待挂载（≤90s）。
- 首次运行**会弹钥匙串授权框，点「允许」**。
- 盘符清单：`setup-mount-smb.sh` 里 `LETTERS=(G H I J K L M N O P)`，新机按需改；运行期取自 `~/Library/Application Support/HomeAvServer/config/drives-config.json`。

### 0.3 验证

```bash
mount | grep smbfs     # 每盘应挂 ~/mnt/{盘符} 且带 nobrowse
ls ~/mnt/G            # 应看到真实文件夹
cat /tmp/mount-smb.log # 健康时基本无新日志；出现「鉴权被拒→降温」字眼说明钥匙串或 NAS 侧有问题
```
- 自我检查口诀：**通了？查钥匙串账号名；拒了？查 NAS 445 和会话；连假账号都一样错了 = NAS 侧问题。**

### 0.4 日常运维速查

```bash
bash 项目 scripts/mount-smb.sh            # 手动跑一轮（幂等）
launchctl kickstart -k gui/$(id -u)/com.homeavserver.mount-smb   # 立刻重跑看门狗
launchctl bootout gui/$(id -u) ~/Library/LaunchAgents/com.homeavserver.mount-smb.plist  # 卸载方案
```

## 1. 问题与根因

- **现象**：NAS 重挂载后，`drives-config.json` 里的 `mountPath`（`~/mnt/{G..P}`）失效，播放/搜索不认盘。
- **根因**：旧方案 `~/mnt/{盘符}` 是指向 `/Volumes/<SMB_SERVER>-{N}` 的**符号链接**。
  macOS 把所有 SMB 共享都挂成同名卷 `<SMB_SERVER>`，重名就按**挂载顺序**加 `-N`（-1…-13）。
  **`-N` 与盘符无关**，重挂载后编号漂移 → 符号链接失效。
- **共享名就是 Windows 盘符单字母**：`//<domain>;<user>@<SMB_SERVER>/{G,H,I,J,K,L,M,N,O,P}`，
  挂到固定路径天然稳定（带域 `<domain>`，见 §0.1）。

## 2. 方案要点

- **挂载机制**：系统 `mount -t smbfs //user@<SMB_SERVER>/{盘符} ~/mnt/{盘符}`，
  自动从**登录用户钥匙串**取 SMB 凭据（和 Finder 同一套），**不需要任何密码文件**。
- **必须用登录用户身份跑**（gui 域 LaunchAgent），**不能放 root LaunchDaemon**：
  root 的钥匙串里没有该凭据，会 `Authentication error`（已实测）。
- **自愈（掉线看门狗）**：`~/Library/LaunchAgents/com.homeavserver.mount-smb.plist`，
  `RunAtLoad` + **`KeepAlive=true`** + `ThrottleInterval 30` → 登录自启，脚本每次退出后
  launchd 30s 再跑一次，**常驻体检循环**。每次体检：未挂载的补挂；已挂载但已死的
  （NAS 掉线/重启留下的死挂载）→ `umount -f` 强制卸载后重挂。探测死挂载带 3s 超时，
  避免死 SMB 挂载让 `ls` 永久卡住。

## 3. 部署（一次性）

```bash
sudo -E bash scripts/setup-mount-smb.sh
```

| 步骤 | 做什么 |
|---|---|
| ① | 卸载 `/Volumes/<SMB_SERVER>-*` 与 `~/mnt/*` 旧挂载 |
| ② | `~/mnt/{盘符}` 从符号链接换成用户属主的真实目录 |
| ③ | 装 `mount-smb.sh` 到 `$HOME/Scripts/` + 写 LaunchAgent plist，清掉旧 root 日志 |
| ④ | 加载 LaunchAgent 并轮询等待挂载（最多 90s） |
| ⑤ | 验证；**未挂上的盘不回滚**，已挂好的保持，Agent 继续自愈 |

**首次运行会弹一次「钥匙串」授权框，点「允许」**（之后永久记住）。想换 SMB 账号：
`sudo -E SMB_USER=xxx bash scripts/setup-mount-smb.sh`（需对应钥匙串条目）。

## 4. 日常运维

```bash
# 手动触发挂载（幂等，已挂的跳过）——排查时用
bash scripts/mount-smb.sh

# 查看挂载
mount | grep smbfs
ls ~/mnt/G        # 应看到 fin / Keep 等真实文件夹

# 确认看门狗在跑（runs 会持续增长）
launchctl print gui/501/com.homeavserver.mount-smb | grep -E "state|runs|last exit"

# 日志（看门狗每 30s 体检，健康时无新日志，掉线/重挂时有记录）
cat /tmp/mount-smb.log

# 卸载整个方案（恢复纯 Finder 挂载）
launchctl bootout gui/501 ~/Library/LaunchAgents/com.homeavserver.mount-smb.plist

# 重新启用
launchctl bootstrap gui/501 ~/Library/LaunchAgents/com.homeavserver.mount-smb.plist
```

server 换盘后：驱动器页点「保存」一次即可刷新 `mountPathExists` 与目录扫描。

## 5. 踩过的坑（防止重蹈）

| 症状 | 原因 | 处理 |
|---|---|---|
| `Authentication error`（root daemon 跑） | root 钥匙串无 SMB 凭据 | 必须 gui 域**用户身份**，见 §2 |
| `File exists` / failed with 64 | 同一共享**已挂在别处**（如诊断时挂到 `/tmp/mtt`） | `umount` 那处再重跑 `mount-smb.sh` |
| `SMB_USER�: unbound variable` | macOS bash 3.2 locale 把变量后的全角字符（`（`）吞进变量名 | 变量后紧跟全角字符必须写 `${VAR}` |
| `Permission denied` 写 `/tmp/mount-smb.log` | 旧版 root 日志残留 root 属主 | 安装时 `rm -f`，脚本不可写自动降级 `/dev/null` |
| 看门狗体检被死挂载卡住 | 死 SMB 挂载的 `ls`/`umount` 会永久 hang | `probe_live`/`force_umount` 全部后台 + 3s 超时 |
| autofs 全挂失败 | `/etc/auto_smb` 对 SMB 内联密码在本机不可靠 | 已放弃，采用本方案 |
| `Authentication error`，但用正确账号手动能连 | **钥匙串裸账号密码过期/错拼**；mount 按 URL 裸名取凭据 | `security add-internet-password`（§0.1）或 Finder 用**与 URL 一致的裸名**重连勾记住 |
| `Authentication error`，**连假账号都同错** | NAS 侧被高频拆挂锤进拒绝/会话占满 | 已带 300s 鉴权退避；停猛试，等 NAS 释放或重启 NAS/SMB |
| `No route to host` rc68 | URL 里账号含 `@`（`//a@b@host` 解析错） | 用裸账号 + 钥匙串，勿在 URL 写 UPN |
| 全盘「死挂载→重挂」循环 | 探针被瞬时 SMB 争用误判且无二次确认 | 用二次确认版 `mount-smb.sh`（≥2026-12-02）|

## 6. 恢复旧符号链接方案（回退）

1. Finder 侧栏打开 NAS `<SMB_SERVER>` → 重新挂载全部共享（`/Volumes` 重新出现）。
2. `scripts/check-mounts.sh` 按顶层目录内容匹配每个 `-N`，重指 `~/mnt/{盘符}`。
3. 驱动器页「保存」刷新。

## 7. 事故复盘：全盘挂载连环事故（2026-12-02）

### 发生了什么
- 曾把探针从「仅卡住超时判死」改成「快速返回但退出码非 0 也判死」。真实 SMB 上是灾难：
  巡检先拆 A 盘 → SMB 连接争用让 B 盘 `ls` 瞬时超 3s → B 判死被拆 → C 被连累 → **全盘逐轮强拆重挂的级联循环**。
- 几十轮高频拆挂把 NAS 锤进**拒绝鉴权**：`mount_smbfs: Authentication error`（rc77），**连假账号也报同一个错**
  → 说明是 NAS 侧会话/来源被拒，不是某个账号被锁。钥匙串裸账号密码若恰巧过期/错拼，症状一模一样，先按 §0.1 排查。

### 教训（已固化进 `mount-smb.sh`，别再退化）
1. **拆挂前二次确认**：`probe_live` 首次判死 → `sleep 2` 重探 → 仍死才 `force_umount`。根除「拆 A → B 误判 → 级联」。
2. **鉴权被拒整轮退避 300s**：mount stderr 含 `authentication|rejected the connection|access denied` → 跳过剩余盘、
   `sleep 300` 整轮降温等 NAS 释放会话；绝不每 30s 全量猛撞。
3. **判死只看「卡住超时」**：快速返回（含瞬时非 0）一律算活——死 SMB 挂载才会永久 hang。

### 排查工具箱
| 命令 | 目的 |
|---|---|
| `mount \| grep smbfs` | 实际挂载点 |
| `nc -z -w 2 <NAS> 445` | NAS 通不通（0 = 通） |
| `mount -t smbfs -o nobrowse "//<user>@<NAS>/G" /tmp/mtt` | 单盘诊断：rc77=鉴权拒 / rc64=该共享已挂别处 / rc68=URL 含@拼错 |
| `smbutil view "//<user>@<NAS>"` | 列共享；同样报错＝NAS 鉴权层问题 |
| 挂一个**假账号** | 连假账号也报同 `Authentication error` = NAS 侧（非账号锁）；账号特意被锁通常报不同错 |
| `security find-internet-password -s <NAS> -a <user>` | 钥匙串条目是否存在（不显密码） |

## 8. 相关文件

- `scripts/setup-mount-smb.sh` — 一次性安装（sudo），本仓库维护
- `scripts/mount-smb.sh` — 幂等挂载脚本，LaunchAgent 调用 / 手动排查
- `scripts/check-mounts.sh` — 只读诊断（符号链接失效时用）
- `~/Library/Application Support/HomeAvServer/config/drives-config.json` — 部署机盘配置（gitignore，不进库）

## 9. SMB 客户端调优（P0 · 2026-11-25）

针对「大量随机查询/浏览/拷贝不吊盘」的挂载层改进，**不涉及 API 项目**（API 只依赖
`mountPath` 存在性 + 普通文件 API，天然受益，无需改代码）。

### 8.1 `~/Library/Preferences/nsmb.conf`（用户级，对所有 SMB 挂载生效）

```ini
[default]
dir_cache_min=60
dir_cache_max=120
max_dirs_cached=1000
max_cached_per_dir=20000
mc_on=yes
```

- 放大**目录/元数据缓存**：随机查询/浏览/拷贝是 metadata 密集，减少 SMB 往返和尾延迟。
- `mc_on=yes`：显式确认 SMB3 多通道（默认已开；Windows 侧多网卡才有增益）。
- 挂载时读取，已在挂载的盘需重挂一次才生效；远端（Windows 侧）新增/改名文件会延迟
  数十秒在 Mac 侧可见（本机自己写的即时可见）。

### 8.2 挂载选项与掉线退避（`mount-smb.sh`）

- 挂载加 `-o nobrowse`：挂载点不进 Finder 桌面/侧栏。
- **NAS 不可达退避**：先用 `nc -z -w 2 {NAS} 445` 探测；tcp445 不通 → 脚本内 `sleep 90`
  再退、5 分钟频控一次日志 → NAS 关机/断网期间每 ~2min 探一次，而不是每 30s 全量猛试
  把日志刷爆（历史 `/tmp/mount-smb.log` 因此长到 125MB）。
- **失败日志频控**：`log_rate` 让「未挂载/挂载失败」每盘每 5 分钟最多记一行；mount 的
  stderr 不再直接灌入 LOG（改用临时文件捕获）。
- NAS 恢复后：下一个体检周期（≤2min）自动全部重挂，路径不变。

### 8.3 重挂生效命令（升级后手动执行一次）

```bash
for L in G H I J K L M N O P; do umount -f ~/mnt/$L 2>/dev/null; done
bash scripts/mount-smb.sh   # 用新配置/新选项全部重挂
mount | grep smbfs                            # 应看到每盘带 nobrowse
```
