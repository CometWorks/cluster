using System.Security.Cryptography;
using ClusterProtocol;

namespace ClusterRegistry;

/// <summary>T-0340 step 5 (Shared/Cluster/SaveFileStream.cs): a save file is streamed as the file it was when opened,
/// from an offset for a resumed fetch, and a file that ends early is an error.</summary>
internal static partial class SelfTest
{
    private static void TestSaveFileStream()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("save-file-stream: " + what);
        }
        const int Size = 1024 * 1024;
        string directory = Directory.CreateTempSubdirectory("save-file-stream-").FullName;
        string path = Path.Combine(directory, "g00000001-s00000001.mps");
        byte[] content = new byte[Size];
        new Random(340).NextBytes(content);
        File.WriteAllBytes(path, content);
        string expected = Convert.ToHexString(SHA256.HashData(content));
        try
        {
            using (FileStream resumed = SaveFileStream.Open(path, Size - 1000))
            {
                var rest = new MemoryStream();
                SaveFileStream.Copy(resumed, rest, 1000);
                Check(
                    rest.ToArray().AsSpan().SequenceEqual(content.AsSpan(Size - 1000)),
                    "a resumed fetch gets the bytes from its offset"
                );
            }
            bool refused = false,
                early = false;
            try
            {
                SaveFileStream.Open(path, Size + 1).Dispose();
            }
            catch (ArgumentOutOfRangeException)
            {
                refused = true;
            }
            Check(refused, "an offset past the end is refused");
            using (FileStream whole = SaveFileStream.Open(path, Size - 10))
                try
                {
                    SaveFileStream.Copy(whole, Stream.Null, 11);
                }
                catch (EndOfStreamException)
                {
                    early = true;
                }
            Check(early, "a file that ends before the announced length is an error");
            // The open file is the one served even when its name is replaced meanwhile (a damaged copy replaced by a fetched one).
            using (FileStream held = SaveFileStream.Open(path, 0))
            {
                File.WriteAllBytes(path + ".new", new byte[10]);
                File.Move(path + ".new", path, true);
                var all = new MemoryStream();
                SaveFileStream.Copy(held, all, Size);
                Check(
                    Convert.ToHexString(SHA256.HashData(all.ToArray())) == expected,
                    "a file replaced while it is served is served as it was opened"
                );
            }
            Console.WriteLine(
                "save-file-stream: resumed, short and replaced files are served right"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
