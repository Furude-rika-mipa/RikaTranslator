# Rika Translator 0.9.4

- 新增内置翻译服务「MCP 外部助手（实时）」：在「AI 翻译」或单游戏设置中选择后，无需填写 API Key，即可通过本地 stdio MCP（`rika_translator`）由外部 Agent 实时接单翻译，适用于所有实时取词与内嵌路线（Ren'Py / Unity / RPG Maker / NW.js / Unreal / 文本 Hook）。
- 新增 4 个实时 MCP 工具：`rika_live_status`、`rika_wait_live`（最长 25 秒长轮询）、`rika_submit_live`、`rika_release_live`。支持 75ms 自动微批合并、预读直通（不包裹临时标签）、按 `CacheKey` 合并去重避免预读重叠重复翻译，以及 `protectedTokens` 控制符校验与分条即时生效。
- 联动「翻译时自动提取词条」：开启后，外部 Agent 可在 `rika_submit_live` 中顺带提交本批新专有名词（零额外 API 请求），经原有词表校验后自动入库。
- 「AI 翻译」页新增内置 MCP 服务卡片，实时展示「助手在线 / 待开启监听」与排队/已完成统计，并提供一键复制监听口令、MCP 配置和连接测试；顶栏状态胶囊同步显示监听状态。
- 修复自动提取词条写入词表后导致原句 `CacheKey` 变化、游戏回滚重查未命中缓存的问题（自动词条仍注入提示词，仅人工词条变更才刷新缓存键）。

0.7.7 及更新版本可在“设置 → 程序更新”下载并安装。完整程序 ZIP 不包含个人设置、API Key、游戏库或译文；更新保留本地 `data` 目录。更新后请在外部助手中刷新 `rika_translator` MCP 连接以加载新增工具。
