# FMD — Fuck Mod Dependency

Minecraft 模组依赖分析与可视化工具。扫描一个 mods 文件夹，自动识别每个 mod（Modrinth / CurseForge 反查），解析依赖关系并生成可交互的**依赖星图**——一张图就是一个整合包，帮助你直观地检查、整理和配置模组。

## 功能

- **自动识别**：通过 SHA1 → Modrinth、murmur2 指纹 → CurseForge（可选，需 API Key）识别每个 jar 的名称、图标、版本、适配的 MC 版本与加载器
- **依赖分析**：依赖取自平台 API（Modrinth `required` / CurseForge `relationType=3`），并用 jar 内 `mods.toml` / `fabric.mod.json` 的声明补齐平台漏标的依赖（仅保留能解析到真实项目的）
- **传递依赖展开**：缺失前置自动补成半透明节点，并按所选 MC 版本 + 加载器逐层展开"依赖的依赖"
- **中文名**：复用 PCL 的 `WikiEntries.txt` 数据库显示中文译名
- **版本推测**：按多数投票自动推测整合包的 MC 版本 / 加载器 / 加载器版本
- **交互式星图**（FMD.UI）：
  - 画布缩放 / 平移、方块拖动、框选、组拖动、Ctrl 加减选
  - 右键菜单：复制文件名、删除本地文件（确认对话框，被依赖的 mod 自动转为半透明缺失节点）、批量删除、选中连线 / 依赖 / 被依赖 / 依赖树
  - 重复安装的 mod 黄色高亮
  - 右上角信息面板（选中 mod 的详情）、左下角统计面板（可点击选中分组）
- **下载引擎**（FMD.Download）：多源（MCIMirror + 官方）多线程 Range 分段下载、断点续传、源自动切换、SHA1 / 大小校验

## 项目结构

| 项目 | 说明 |
|---|---|
| `FMD` | 核心控制台程序：分析引擎（Modrinth / CurseForge 客户端、jar 元数据解析、依赖分析） |
| `FMD.UI` | Avalonia 桌面应用：依赖星图可视化与交互 |
| `FMD.Download` | 下载引擎类库（供未来"下载缺失 mod"等功能使用） |

## 快速开始

要求：.NET 9 SDK

```bash
# 构建全部
dotnet build FMD.sln

# 命令行分析
dotnet run --project FMD -- "D:\...\.minecraft\mods" mods.json

# 启动图形界面
dotnet run --project FMD.UI
```

## 命令行用法

```
FMD <mods-folder-path> [output-json-path]
```

- 只扫描 mods 文件夹**根目录**的 `.jar`（子文件夹中的文件不加载）
- 输出 `mods.json`：每个 mod 的 Modrinth 项目 ID、中英文名、图标、版本、适配的 MC 版本 / 加载器、依赖列表；缺失前置以 `isMissingDep` 标记
- 启动器版本列表等数据缓存在程序目录 `Data/` 下（每日刷新）

## 配置

- **CurseForge API Key**（可选）：写入 `%APPDATA%/FMD/settings.json`：

  ```json
  { "curseForgeApiKey": "你的Key" }
  ```

  不配置时仅使用 Modrinth；无 Key 时历史缓存依然生效

- **中文名数据库**：程序目录 `Data/WikiEntries.txt`（PCL 的 WikiEntries 格式），缺失时中文名不可用

## 设计理念

- **一张星图 = 一个整合包**：整合包的 MC 版本、加载器、加载器版本是固定的，所有数据围绕这个组合展示
- **本地 jar 显示它自己的数据**：MC 版本优先显示 jar 内声明的版本区间（如 `[1.21,1.22)`），半透明缺失节点显示项目级版本区间
- 依赖检测对齐 PCL 方案，并在其基础上补齐平台 API 漏标但 jar 自己声明的依赖

## 许可证

[MIT](LICENSE)
