# Jellyfin Ratings 插件

用 MDBList / TMDb / 豆瓣 / AniList 等外部来源的评分替换 Jellyfin 内置评分的**服务端插件**，仅支持 **Jellyfin 12（net10.0）**。

---

## 核心功能

- **多来源聚合**：支持 MDBList（IMDb、TMDb、烂番茄、Metacritic、Trakt、Letterboxd、MAL）、TMDb、AniList、Kinopoisk、豆瓣、AlloCiné 及烂番茄 / Metacritic 认证角标。
- **分集 / 分季评分**：自动回溯剧集 TMDb ID，分集与分季页只展示对应层级评分。
- **详情页秒开**：路由进入即并发拉数，服务端 + 浏览器双层持久化缓存，过期先展示旧值再后台刷新，无原生评分跳变。
- **持久化与预热**：流式磁盘缓存支持配置保留天数、容量上限与一键清空；提供手动预热与定时维护计划任务。
- **稳定低开销**：单源失败隔离与熔断，切页自动中止旧请求、按需监听 DOM，避免常驻轮询与内存泄漏。
- **免改文件 & 安全**：零磁盘写入注入脚本与本地嵌入图标；密钥仅存服务端，查询接口默认鉴权并限流，`/Ratings/v1/health` 可一键诊断。

---

## 安装与启用

**环境要求**：Jellyfin 12.x（10.11 及更早版本不支持）。

### 方式一：插件仓库安装（推荐）

仓库清单位于仓库根 `manifest.json`，插件包托管在 GitHub Release 资产上。把下面地址添加到 Jellyfin：

```
https://raw.githubusercontent.com/zian-yan/jellyfin-plugin-ratings/main/manifest.json
```

1. 控制台 → **插件** → 右上角 **仓库**（Repositories）→ 点 **+**
2. 名称填 `Ratings`，URL 粘贴上面那行 → **保存**
3. 切到 **目录**（Catalog）标签，找到 **Ratings** → 点 **安装**
4. 按提示重启 Jellyfin


### 方式二：手动安装

1. 从 [Releases](https://github.com/zian-yan/jellyfin-plugin-ratings/releases) 下载 `ratings-1.0.0.0-jf12.zip`；本地执行 `bash build.sh` 也会产出同样内容的 `dist/ratings-jf12.zip`。
2. 解压到插件目录，目录名建议带版本号：

   ```
   <Jellyfin 数据目录>/plugins/Ratings_1.0.0.0/
       Jellyfin.Plugin.Ratings.dll
       meta.json
   ```

   - Linux 默认：`/var/lib/jellyfin/plugins/`（Docker 为 `/config/plugins/`）
   - Windows 默认：`%LOCALAPPDATA%\jellyfin\plugins\` 或安装目录下的 `data/plugins`
   - 目录权限需与 Jellyfin 运行用户一致（`chown -R jellyfin:jellyfin`）

3. 重启 Jellyfin，在 **控制台 → 插件** 确认 **Ratings** 状态为 `Active`。

### 启用与验证

1. 进 **Ratings → 设置**，填 MDBList / TMDb API Key，按需勾选数据源，保存。
   （页面入口：`/web/index.html#/configurationpage?name=ratings`）
2. 打开任意影片详情页，硬刷新一次（`Ctrl+F5`，或清 Jellyfin Media Player 的缓存目录）。
3. 打开 `/Ratings/v1/health` 确认：
   - `injectionActive: true` → 注入生效
   - `sources.mdblist.keyConfigured: true` → 密钥已读取（需登录后查看；未登录只返回版本、注入状态与缓存条数）
   - 点开一部电影后 `cacheEntries` 应大于 0

> **关于「API 需要登录态」**：默认开启。浏览器端由注入脚本自动带 token，用户无感知；但用 `curl` 或第三方脚本直接调 `/Ratings/v1/lookup` 时需要带 Jellyfin API Key（`?api_key=...` 或 `Authorization` 头）。若你的场景需要匿名调用（例如公开库），可在设置里关掉，同时建议把「单客户端查询上限」调小。

> **卸载 / 回滚**：删除插件目录并重启即可，插件不写数据库、不改媒体元数据。只想临时停用前端渲染，把 `EnableWebInjection` 关掉即可，服务端接口仍可单独使用。

---

## 附：来源与许可

评分数据来自 MDBList、TMDb、AniList、Kinopoisk、豆瓣、AlloCiné、Rotten Tomatoes、Metacritic 等第三方服务，使用时请遵守各自条款（尤其 TMDb 要求署名）。来源 logo 归各自权利人所有，仅用于标识数据出处。
