# Rika Translator 0.9.3

- 修复 Ren'Py 8（如 8.3.x）版本号识别：优先读取 `renpy/vc_version.py` 并要求版本号以数字开头，解决 `renpy/__init__.py` 中 `version_only = ".".join(...)` 被误识别为 `.` 从而拦截安装适配的问题；程序启动与生成安装计划时也会自动修正既有异常版本记录。
- 强化 Ren'Py 实时翻译适配器的中文字体覆盖：自动兼容 `FontGroup`、`gui.*_font` 及 `store` 中的 `*_font` 字体变量，并通过 `config.font_replacement_map` 映射游戏硬编码日文/外文字体，解决自定义界面缺字问题；同时保留 `FontGroup` 中 `NotoEmoji` 等特定码点区间，不破坏 Emoji 显示。

0.7.7 及更新版本可在“设置 → 程序更新”下载并安装。完整程序 ZIP 不包含个人设置、API Key、游戏库或译文；更新保留本地 `data` 目录。已安装的 Ren'Py 游戏如需更新新版字体适配脚本，可在退出游戏后先“卸载与恢复”再重新“检查并安装适配”。
