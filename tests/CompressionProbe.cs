using System.IO.Compression;
using System.Text;
using SuperDepot;

static class CompressionProbe
{
    public static bool SmallerThanDeflate()
    {
        var body = new StringBuilder();
        body.Append("local M = {}\n");
        for (int i = 0; i < 400; i++)
            body.Append("function f_").Append(i).Append("(a, b)\n  return a + b + ").Append(i).Append("\nend\n");
        body.Append("return M\n");
        var zip = Pack(body.ToString());
        var stored = PackageCodec.ToStoredPackage(zip);
        if (!PackageCodec.IsHighRatio(stored) || stored.Length >= zip.Length)
            return false;
        var opened = PackageCodec.OpenZip(stored);
        return Depot.Validate(opened).IsValid && Depot.Validate(stored).IsValid;
    }

    public static bool RejectsHugeDictionary()
    {
        var package = new byte[16];
        package[0] = (byte)'S';
        package[1] = (byte)'D';
        package[2] = (byte)'P';
        package[3] = (byte)'K';
        package[4] = 1;
        package[5] = 1;
        package[6] = 100; // uncompressed size
        package[10] = (byte)((2 * 5 + 0) * 9 + 3);
        package[14] = 0x40; // dictionary 0x40000000
        return Depot.Validate(package).Errors.Single().Code == "INVALID_ARCHIVE";
    }

    static byte[] Pack(string lua)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("superdepot.json").Open()))
                writer.Write("{\"key\":\"demo/score\",\"version\":\"1.2.0\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}");
            using (var writer = new StreamWriter(zip.CreateEntry("src/lua/core/main.lua").Open()))
                writer.Write(lua);
        }
        return buffer.ToArray();
    }
}
