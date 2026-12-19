# 歌手插件契约变更记录

## 契约 7

- `ISingerProvider.DiscoverAsync` 直接返回 `ImmutableArray<USinger>`。移除 `SingerDiscoveryResult`、`SingerDiscoveryEntry` 和 `SingerAvailability`。
- 卸载与歌手操作接口直接接收 `USinger`，`SingerActionContext.Singers` 提供同一提供方的发现快照。
- 安装提交后由宿主在后台重新发现歌手。插件负责报告歌手资源问题，`InstalledSingerLocation` 只提供身份和位置。
- 最低兼容版本提高到 7，旧版插件需要迁移并重新编译。

## v6

- 新增 `ISingerActionProvider`。提供方可为每个歌手声明操作、说明、确认文案和危险标记。宿主在用户确认后执行操作，并刷新歌手列表。 

最低兼容版本为 4。

## v5

- 新增 `IInstallSource.OriginalPath`，用于读取文件选择器返回的原始本地路径。
- 新增 `SingerInstallException.IsTerminal`，用于终止当前安装会话并显示失败结果。
- 新增 `SingerDiscoveryEntry.KeepInCatalog`，允许在资源异常时保留歌手。歌手实例及渲染器必须有效。
- 新增 `PluginFieldDescriptor.UseRadioButtons` 和 `PluginFieldOption.Description`，支持将单选字段显示为单选按钮组，并在选中选项时展示说明。

最低兼容版本为 4。

## v4

- 宿主加载时开始检查 `SingerPluginAttribute` 声明的契约版本。契约版本同时覆盖 `OpenUtauMobile.Plugin.Abstractions` 和向插件提供的 `OpenUtau.Core` API。
- 新增 `SingerPluginContract.MinimumCompatibleVersion`，最低兼容版本设为 4。使用契约 3 或更早版本的歌手插件需要更新并重新编译。

## v3

- 移除 `SingerDiscoveryEntry.Diagnostics`、`SingerDiscoveryResult.Diagnostics` 和 `SingerDiscoveryResult.IsComplete`。发现结果只返回条目，扫描诊断通过日志记录。

## v2

- 以 Web 设置会话取代声明式设置。移除 `ISingerPluginRegistrar.RegisterSettings` 和 `IPluginSettingsHandler`，新增 `ISingerPlugin.GetWebSettingsAsync`、`ISingerPlugin.OpenWebSettingsAsync` 和 `IPluginWebSettingsSession`。

## v1

- 引入歌手插件契约，支持声明插件入口，登记歌手类型、发现提供方和安装器，并提供声明式设置。
