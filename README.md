# SuperDepot C# SDK

面向 .NET 6，依据 SuperDepot_Principle 的 9a1402e 版 SDK 与 Lua 库草案。无第三方依赖。

## 构建和测试

在仓库根目录运行，测试程序遇到断言失败即以非零状态退出。

```sh
dotnet build tests/Tests.csproj -c Release
dotnet run --project tests -c Release --no-build
dotnet pack src/SuperDepot.csproj -c Release
```

## 用法

引用 src/SuperDepot.csproj，使用 SuperDepot 命名空间。以下示例假定 store 已实现 IPackageStore，key 来自发布配置或索引。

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

不需要持久化缓存时可直接调用 `Depot.DownloadAndImportAsync(store, key, destination, sha256FromIndex)`。校验失败返回首个错误，存储异常和取消向调用方传播。上传成功后才调用索引更新，更新失败时需由存储实现或调用方处理已上传对象。

## 协议与边界

- 当前约定使用 ZIP，普通文件总解压量最多 128 MiB。根目录 superdepot.json 为 UTF-8 JSON，例如 `{"type":"lua-library","luaDir":"src/lua"}`。只导入该目录树内小写 .lua 文件，保留相对层级。SDK 不执行脚本。
- 可选摘要为整个 ZIP 的 SHA-256 十六进制串，忽略大小写。索引提供摘要时务必传入。仅做结构校验不能保证包来源可信。
- 目标必须是可信、可写、无链接的已有父目录下的新目录。请确保操作期间其他进程不会修改父目录。SDK 在同级临时目录用独占新建检查实际文件系统冲突，再整体移入。不会合并已有目录。
- IPackageStore 由宿主接入 R2，按键读写完整包并维护索引。未固定桶、对象键、鉴权、名称和版本字段或索引格式。测试使用内存存储。
