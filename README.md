# SuperDepot C# SDK

面向 .NET 6，依据 SuperDepot_Principle 的 SDK 与 Lua 库草案。无第三方 NuGet 依赖（R2 使用内置 HttpClient + SigV4）。

## 构建和测试

在仓库根目录运行，测试程序遇到断言失败即以非零状态退出。

```sh
dotnet build tests/Tests.csproj -c Release
dotnet run --project tests -c Release --no-build
dotnet pack src/SuperDepot.csproj -c Release
```

## 用法

引用 src/SuperDepot.csproj，使用 SuperDepot 命名空间。

### 本地或自定义存储

实现 `IObjectStore`。定义与版本包只在不存在时创建；目录对象可覆盖；注销封存公开包/索引到 `history/` 后删除公开路径。

```csharp
var package = File.ReadAllBytes("score.zip");
var check = Depot.Validate(package);
foreach (var error in check.Errors)
    Console.WriteLine($"{error.Code} {error.Path} {error.Reason}");

await Depot.RegisterAsync(store, "demo/score", "lua-library");
var published = await Depot.PublishAsync(store, "demo/score", package);
var packages = await Depot.ListPackagesAsync(store);
var versions = await Depot.ListVersionsAsync(store, "demo/score");
var registration = await Depot.GetRegistrationAsync(store, "demo/score");
if (published.Succeeded)
{
    // 省略版本或传 "latest" 取当前有效最高版本
    await Depot.DownloadAsync(store, "demo/score", null, "packages/score");
    await Depot.DownloadAndImportAsync(store, "demo/score", published.Version!, "map/scripts/score");
}
await Depot.RetractAsync(store, "demo/score", published.Version!); // 鉴权撤回指定版本（删除公开与封存对象）
await Depot.UnregisterAsync(store, "demo/score"); // 封存公开包后不可再下载；重新注册可恢复
```

`PublishPathAsync` 接受目录、ZIP 或 SDPK。目录自身就是包根。清单里的 `key` 与 `version` 必须和发布目标一致，不会从文件名补值。`GetRegistrationAsync` 区分已注册、未注册与查询失败。`DownloadAsync` / `Extract` 保留完整包；`DownloadAndImportAsync` / `Import` 只写 Lua。下载前须已注册；`latest` 按版本目录中有效版本的三段数字取最高值。

`PackageIdentity.SupportedTypes` 是当前支持的包类型清单；`Depot.Init(directory, type)` 按类型生成包根 `superdepot.json`（默认字段需作者确认），未知类型拒绝，已有清单不覆盖。

### Cloudflare R2（显式凭证）

凭证必须通过构造参数或 `R2Config` 传入。**SDK 不会读取环境变量**（含 `AWS_*` / `R2_*`）。

```csharp
var credentials = R2Credentials.FromConfig(new R2Config
{
    AccountId = "YOUR_CLOUDFLARE_ACCOUNT_ID",
    AccessKeyId = "YOUR_R2_ACCESS_KEY_ID",
    SecretAccessKey = "YOUR_R2_SECRET_ACCESS_KEY",
    Bucket = "your-bucket-name",
    Region = "auto"
});

using var store = new R2PackageStore(credentials);
await Depot.RegisterAsync(store, "demo/score", "lua-library");
await Depot.PublishAsync(store, "demo/score", package);          // 写入 1.2.0，不覆盖
await Depot.DownloadAndImportAsync(store, "demo/score", "1.2.0", "out");
```

读取走匿名公开基址，默认 `https://superdepot-files.ra3superwb.com`，可用 `publicBaseUrl` 替换。公开地址不带桶名，也不附带签名或凭证；失败时不会改用签名读取。写入仍使用凭证里的 endpoint。没有凭证时不会发出写请求。

对象键：

| 键 | 内容 |
| --- | --- |
| `definitions/{key}.json` | 注册定义，只有 `key` 和 `type` |
| `packages/{key}/{version}` | 固实 LZMA 包，魔数 `SDPK` |
| `index/{key}/{version}.sha256` | 上述存储字节的 SHA-256 |
| `catalog/packages.json` | 当前已注册包列表 |
| `catalog/versions/{key}.json` | 某包已发布版本列表 |

先写版本包，再写索引，再更新版本目录。定义与版本对象带 `If-None-Match: *`；目录对象可覆盖写入。索引与目录都写成功才算发布成功；失败时结果为未完成，缺少索引的包不能导入。同一版本再次发布不会覆盖。只有已有包逐字节相同且索引缺失时，重试才补写索引。注销先把公开包/索引封存到 `history/` 再删除公开路径与定义，并更新包目录；默认不永久丢弃历史字节，重新注册时恢复。

传入的 ZIP 会在发布时改写成 `SDPK`；已经是 `SDPK` 的字节保持不变。`validate` / `import` 两种都能读。异常消息经脱敏，不含密钥原文。

旧布局 `packages/{key}` 和 `index/{key}.sha256` 不能当作注册记录或版本索引。

## 协议与边界

- 逻辑内容仍是 ZIP：根目录 `superdepot.json` 为 UTF-8 JSON，例如 `{"key":"demo/score","version":"1.2.0","type":"lua-library","luaDir":"src/lua"}`。`version` 是三段无前导零的十进制数。普通文件总解压量最多 128 MiB，隐藏文件一并保留。只导入 `luaDir` 内小写 `.lua` 文件，保留相对层级。SDK 不执行脚本。
- 存进存储的字节是固实 LZMA（7-Zip 的高压缩率算法，字典最大 8 MiB，`bt4`，fast bytes 128），外层魔数 `SDPK`。解压字典上限 16 MiB。作者仍可提交 Deflate ZIP；`PublishAsync` 校验通过后改写成 `SDPK`。索引摘要是存储字节的 SHA-256，不是原来的 ZIP。
- 可选摘要为所给包字节的 SHA-256 十六进制串，忽略大小写。索引提供摘要时务必传入。仅做结构校验不能保证包来源可信。
- 目标必须是可信、可写、无链接的已有父目录下的新目录。请确保操作期间其他进程不会修改父目录。SDK 在同级临时目录用独占新建检查实际文件系统冲突，再整体移入。不会合并已有目录。
- `R2PackageStore` 写入时按路径风格把对象放进指定桶，鉴权为 SigV4，服务名 `s3`。读取不使用这组凭证。单元测试使用假 HTTP 服务，覆盖缺凭证、环境变量、错凭证、匿名读取与不可覆盖的版本写入。
