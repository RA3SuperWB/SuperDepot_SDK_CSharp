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

实现 `IPackageStore`，或使用宿主自己的存储。`key` 来自发布配置或索引。

```csharp
var package = File.ReadAllBytes("score.zip");
var check = Depot.Validate(package);
foreach (var error in check.Errors)
    Console.WriteLine($"{error.Code} {error.Path} {error.Reason}");

var published = await Depot.PublishAsync(store, key, package);
if (published.IsValid)
{
    var downloaded = await store.DownloadAsync(key, CancellationToken.None);
    var result = Depot.Import(downloaded, "map/scripts/score", sha256FromIndex);
    if (result.IsValid) File.WriteAllBytes("cached-score.zip", downloaded);
}
```

不需要持久化缓存时可直接调用 `Depot.DownloadAndImportAsync(store, key, destination, sha256FromIndex)`。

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
await Depot.PublishAsync(store, "demo/score", package);          // 发布
await Depot.PublishAsync(store, "demo/score", packageV2);        // 同 key 更新
await Depot.DownloadAndImportAsync(store, "demo/score", "out");  // 拉取并导入
```

对象键：`packages/{key}` 存固实 LZMA 包（魔数 `SDPK`），`index/{key}.sha256` 是该存储字节的摘要。传入的 ZIP 会在发布时重写成这个格式；已经是 `SDPK` 的字节保持不变。`validate` / `import` 两种都能读。异常消息经脱敏，不含密钥原文。

校验失败返回首个错误，存储异常和取消向调用方传播。上传成功后才调用索引更新，更新失败时需由存储实现或调用方处理已上传对象。

## 协议与边界

- 逻辑内容仍是 ZIP：根目录 `superdepot.json` 为 UTF-8 JSON，例如 `{"type":"lua-library","luaDir":"src/lua"}`。普通文件总解压量最多 128 MiB。只导入该目录树内小写 .lua 文件，保留相对层级。SDK 不执行脚本。
- 存进存储的字节是固实 LZMA（7-Zip 的高压缩率算法，字典最大 8 MiB，`bt4`，fast bytes 128），外层魔数 `SDPK`。解压字典上限 16 MiB。作者仍可提交 Deflate ZIP；`PublishAsync` 校验通过后改写成 `SDPK`。索引摘要是存储字节的 SHA-256，不是原来的 ZIP。
- 可选摘要为所给包字节的 SHA-256 十六进制串，忽略大小写。索引提供摘要时务必传入。仅做结构校验不能保证包来源可信。
- 目标必须是可信、可写、无链接的已有父目录下的新目录。请确保操作期间其他进程不会修改父目录。SDK 在同级临时目录用独占新建检查实际文件系统冲突，再整体移入。不会合并已有目录。
- `R2PackageStore` 按上表对象键读写指定桶；鉴权为 SigV4，服务名 `s3`。单元测试使用内存假 HTTP 服务，覆盖缺凭证、错凭证、只读拒写与授权读写。
