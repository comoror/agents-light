# Agents Lights

一条置顶的状态灯条，给**桌面上所有在跑的编码 agent** 用：一个会话一盏灯，不用切窗口就能看到谁在跑、谁在等你、什么刚结束。

它从 [DSH Lights](https://github.com/comoror/dsh-lights) 长出来。那个版本只认 DeepSeek Harness；这个版本想同时管住桌面上的几个 agent。

## 现在的状态

灯条本体已经能跑，**多 agent 采集还在做**。当前进度：

| Agent | 状态来源 | 进度 |
|---|---|---|
| DeepSeek Harness | 插件推送 HTTP 快照 | ✅ 可用 |
| Claude Code | `~/.claude/projects/**/*.jsonl` + hooks | 计划中 |
| Codex | `~/.codex/sessions/**/rollout-*.jsonl` + hooks | 计划中 |
| MiMo Desktop | `%APPDATA%\Xiaomi MiMo\db\rolechat.db`（`task_status` 四态） | 计划中 |

## 设计要点

**颜色只表示状态，agent 用图标区分。** 五种状态：

| 灯 | 状态 | 含义 |
|---|---|---|
| 旋转弧 | `running` | 有一轮正在进行 |
| 🟢 | `done` | 已完成，你还没看 |
| 🟡 闪烁 | `waiting` | 等你批准或回答 |
| 🔴 | `error` | 上一轮失败 |
| ⚪ | `idle` | 安静 |

agent 图标从**各家的可执行文件里实时提取**（`Icon.ExtractAssociatedIcon`），所以你看到的永远是它们自己的品牌图标，而不是我们画的替代品。MSIX 安装的 agent（Claude、Codex）路径带版本号，升级会变，因此按 `Get-AppxPackage` 动态解析而不是写死；提取不到时退化成单色字母。

会话多时（超过 5 个）自动收成按 agent 计数的紧凑模式，悬停展开：

```
🐋2  ✳1  ◻1  ▼1
```

## 环境要求

- Windows 10/11
- .NET 9 Desktop Runtime

## 编译

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

产物在 `bin/Release/net9.0-windows/win-x64/publish/agents-light.exe`。

## 许可证

MIT。

各 agent 的图标属于各自的商标所有者，本程序只在运行时读取本机已安装应用的图标用于识别，不随包分发。
