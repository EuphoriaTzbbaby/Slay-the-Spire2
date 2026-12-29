# 尖塔 AI 陪玩

《杀戮尖塔 2》单人托管与双人陪玩项目。游戏端使用 C#，语音服务使用 Python，通过本机 WebSocket 通信。

## 用户手册

如何在游戏里安装和使用：[docs/用户手册.md](docs/用户手册.md)。

## 目录与分工

```text
.
├── game/                  # 游戏主代码与上游子模块
│   ├── spire-buddy/        # 聊天与自动操作基础（子模块）
│   ├── STS2-Agent/         # 双开联机与接口基础（子模块）
│   ├── CombatSolver/      # 战斗求解基础（子模块）
│   └── legacy/            # 后续 C# 游戏主代码开发目录
├── voice/                 # Python 语音服务开发入口
├── protocol/              # 通信协议、Schema 和消息示例
├── docs/                  # 需求、协作说明、历史日志与汇报材料
├── scripts/               # 仓库检查和联调脚本
└── .github/               # 自动检查与 PR 模板
```

## 获取完整源码

```bash
git clone --recurse-submodules https://github.com/EuphoriaTzbbaby/Slay-the-Spire2.git
cd Slay-the-Spire2
```

已有克隆更新后执行：

```bash
git submodule sync --recursive
git submodule update --init --recursive
```

子模块锁定到主仓库记录的提交，不要使用 `--remote` 随意更新。三个上游的修改应先提交到团队可访问的 fork，再更新主仓库的 URL 和提交引用，避免成员无法获取未发布的本地修改。

## 当前状态

正式 C# 工程在 [game/legacy/](game/legacy/README.md)。单人模式读取当前牌局，对接可选的 SpireAdvisor / SpireNet 推荐、单步和自动爬塔。没有加载 SpireAdvisor 时可使用 CombatSolver 战斗桥接。输入“现在能选哪些牌”可以核对奖励，说“帮我选第二张”会核对入组结果。单人对局里说“走一步”只执行一次 SpireNet 首选动作。

语音基本调试版已加入三种交流模式：**文字→文字、语音→文字、语音→语音（保留文字）**，游戏启动时默认关麦。双击 Q 会按需启动语音服务，默认开启语音回复。可在设置改为只回文字。再次双击 Q 关闭收音，每句停顿后自动接收下一句，日常不需要终端。开发机首次 `python3 scripts/voice_dev.py setup` 后重新安装 Mod，自动配置本机入口；面向玩家的包须附带同平台语音运行时及模型，Windows 包通过 `package_release.py --voice-runtime` 纳入。现有纯文字包不具备独立语音组件。Windows 音频与完整玩家安装包仍待实机验收，详见 [voice/README.md](voice/README.md)。

语音采用 WebRTC VAD、Vosk 和可选的小棉花（Paraformer 校正、流式播报）。自动模式保留系统语音回退。播报时暂时屏蔽麦克风以减少回声。语音组需交付的工作、接口兼容与验收边界见[语音组对接清单](docs/语音模块-接口与参数分析.md)。

## 双人同机试玩

在安装了游戏的 Apple Silicon Mac 上运行以下命令。主端选角并确认出发，副端自动加入。地图按玩家投票前进，战斗可点「到你了」交接，或点「暂停」手动接管。副端按本地规则使用自己的手牌，独立领取奖励。可以先问“队友下一步怎么打”，再说“队友只出一张”。问“队友该拿哪张”按队友自己的牌组和奖励分析。

```bash
python3 scripts/game_dev.py build
python3 scripts/coop_launch.py pair
```

查看 [双人试玩与实机测试](docs/双人同机联调.md) 和 [本机控制接口](protocol/coop.md)。适配范围为同机双开与基本攻防，通用多人求解与跨机器部署仍待验证。

## 验证

```bash
python scripts/check_repository.py
python scripts/game_dev.py check
python scripts/voice_dev.py check
```

检查需要 Python 3.11+，控制检查另需 .NET 9 SDK；语音检查需先安装语音环境，不启动游戏或采集麦克风。构建和安装主 Mod 见 [主工程说明](game/legacy/README.md)。主工程编译需要本机游戏程序集。开发与 GitHub 提交约定见 [AGENTS.md](AGENTS.md)。

## 文档

- [项目环境与资源](docs/项目环境与资源.md)：已有云服务器和 MySQL，后续接入云端登录与同步。
- [API Key 本地加密与账户档案](docs/APIKey本地加密存储与账户档案.md)：跨平台文件、解锁密码和本机自动解锁。

- [项目分工](docs/项目分工.md)：马同学、胡同学负责语音；游戏负责人负责集成与交互，另外两位同学负责策略优化。

- [单人版需求](docs/AI陪玩搭子-简版需求分析.md)
- [单人版游戏模块开发规划](docs/单人版游戏模块开发规划.md)：复用方案、模块职责、开发阶段与验收安排。
- [单人版游戏模块开发进度](docs/单人版游戏模块开发进度.md)：完成标 ✓，未完成或未验证标 ✗。
- [双人版需求](docs/AI双排陪玩-简版需求分析.md)
- [语音开发与 API](docs/语音模块-开发功能与API.md)：Windows 优先。
- [GitHub 团队协作](docs/GitHub团队协作与主分支保护.md)
- [Github代码提交指南](docs/Github代码提交指南.md)：创建分支、保存提交、上传代码及 PR 流程（以语音模块为例）。
- [游戏内窗口与 API 手动验证](docs/游戏内窗口与API手动验证.md)：加载 Mod、测试密钥和文字聊天。
- [Windows 加载 Mod 指南](docs/Windows-加载Mod指南.md)：给 Windows 队友的构建、安装、验收现象与问题回传清单。
- [待办：AI 局势感知与开发迭代](docs/待办-AI局势感知与开发迭代.md)：各界面快照、提示词、卡牌文本查询，以及改代码必须重启的应对方案。
- [待办：决策策略化](docs/待办-决策策略化.md)：选牌/商店/遗物/休息点/地图改为规则与求解器优先，LLM 只做解释。
- [文字聊天使用与开发记录](docs/游戏模块文字聊天开发记录.md)
- [游戏开发入口](game/README.md)
- [语音开发入口](voice/README.md)
- [协议入口](protocol/README.md)

API 密钥、个人配置、录音、模型权重和构建产物不进入源码仓库。上游项目保留各自许可证与历史，根目录许可证不替代第三方许可。
