# 技能随行

![技能随行](Assets/banner.svg)

适用于 Everywhere 的聊天输入扩展。在输入框输入 `/`，打开技能与 MCP 选择面板。

- 分类为最近使用、技能、MCP。
- 面板以浮层形式悬浮在输入框上方（窗口放不下时落到输入框下方），不占用输入区高度。
- 输入 `/` 后继续输入名称或描述，可筛选列表。
- 使用方向键选择和切换分类，Enter 或 Tab 添加，Esc 关闭面板。
- 已选项目显示为宿主附件芯片，点击芯片上的移除按钮即可去掉。
- 同一对话在发送后会把本次附件带回下一轮草稿；切换对话分别管理。
- 最近使用保留最近 30 个项目，并在模组数据目录保存。

## 生效方式

选择技能或 MCP 后，模组通过宿主 `ModAttachment` 把结构化附件加入当前草稿。附件随用户消息进入对话图，并由宿主持久化。

发送前，技能附件会解析当前启用的技能正文和原始文件路径，写入该条用户消息的模型上下文。技能列表来自宿主已启用且有效的技能目录。

选择 MCP 后，`IChatToolRulesetRegistry` 只放行当前用户消息上已附加的 MCP 插件。MCP 连接及函数调用沿用宿主实现与权限审批。正在执行的生成继续使用创建时的工具作用域。

草稿、待发送队列和历史消息中的附件由宿主持有。模组停用或卸载后，历史附件仍可加载，并回退到附件上的 `FallbackPrompt`。

## 架构

![技能随行架构图](architecture.svg)

## 安装

从 [GitHub Releases](https://github.com/Makitoid/slash-context-for-everywhere/releases/latest) 下载 `makitoid.slash-context-1.0.0.zip`，或在本地构建后导入 `bin/Release/net11.0/makitoid.slash-context-1.0.0.zip`。

发布包是通用模组（`universal`，`net11.0`），依赖内置 `everywhere.api`，以及宿主提供的 `ModAttachment` / `IChatToolRulesetRegistry`。

## 兼容性

宿主版本范围声明为 `[1.0.0-canary.20261223.44,2.0.0-0)`，模组 API 范围 `[1.0.0,2.0.0-0)`。

- 最低支持 `1.0.0-canary.20261223.44`，这是首个提供持久化模组附件和工具规则集扩展点的发布版本。
- 选择面板的 Esc / Enter / 方向键仍需拦截 `ChatWindow.HandleKeyDown`，因此继续用宿主版本范围约束兼容性。

## 构建

安装 .NET 11 SDK，将 `Everywhere.local.props.example` 复制为 `Everywhere.local.props` 并配置宿主路径，然后运行 `dotnet build -c Release -t:EverywherePack`。

在 `tests` 目录运行 `dotnet test -c Release` 执行集成验证。

## 宿主集成

界面通过 `everywhere.api` 的输入区插槽注册。技能与 MCP 选择写入宿主 `ModAttachment`，MCP 工具筛选通过 `IChatToolRulesetRegistry` 注入。选择面板的键盘处理仍使用可撤销的窗口按键挂钩。

停用模组会移除界面、注销附件处理器和工具规则，并解除按键挂钩。最近使用的项目 ID 写入模组自己的数据目录。选择技能后，其内容随对话请求发送至用户配置的模型服务。选择 MCP 后，宿主按已有配置建立连接并提供工具。
