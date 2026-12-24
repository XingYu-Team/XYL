// IMetaCacheStore.cs —— 元数据缓存的抽象（IStore 风格的原子写 / 坏文件隔离 / 列举）。
// 默认实现 FileMetaCacheStore 直接管理 cache/ 目录；宿主或平台也可传入自己的适配器（例如基于 IStore）。
namespace XingYu.Downloads;

/// <summary>cache/ 下的一个文件（只读元信息）。Name 为纯文件名（如 version_1.20.4.json）。</summary>
public sealed record MetaCacheFile(string Name, long Bytes, long MtimeUnix);

/// <summary>
/// 元数据缓存存储契约。实现必须保证：
/// 1) WriteAsync 原子写（临时文件 + 替换），中途崩溃不留半截目标文件；
/// 2) 坏文件通过 QuarantineAsync 隔离（改名保留，绝不静默删除）；
/// 3) name 只接受单层安全文件名，拒绝路径分隔符与 ..。
/// </summary>
public interface IMetaCacheStore
{
    /// <summary>读取文本；文件不存在返回 null（存在但为空返回 ""）。IO 异常向上抛由调用方处理。</summary>
    Task<string> ReadAsync(string name, CancellationToken ct = default);

    /// <summary>原子写入 UTF-8 无 BOM 文本。</summary>
    Task WriteAsync(string name, string content, CancellationToken ct = default);

    /// <summary>删除文件；返回是否真的删掉了（不存在返回 false）。</summary>
    Task<bool> DeleteAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// 隔离坏文件：改名保留（默认 {name 去扩展名}.corrupt-{unixms}{扩展名}）。
    /// 文件不存在返回 null；返回隔离后的文件名。不得用删除代替隔离。
    /// </summary>
    Task<string> QuarantineAsync(string name, CancellationToken ct = default);

    /// <summary>列出以 prefix 开头、扩展名为 .json 的缓存文件（不含 .corrupt-* 隔离文件）。</summary>
    Task<IReadOnlyList<MetaCacheFile>> ListAsync(string prefix, CancellationToken ct = default);

    /// <summary>读取单个文件的元信息（大小/修改时间）；不存在返回 null。</summary>
    Task<MetaCacheFile> StatAsync(string name, CancellationToken ct = default);
}