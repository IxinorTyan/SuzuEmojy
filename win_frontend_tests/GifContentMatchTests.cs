using System;
using System.IO;
using System.Linq;
using System.Threading;
using SuzuEmojy.Windows;

internal static class GifContentMatchTests
{
    internal static void Check(string output)
    {
        byte[] gif = Convert.FromBase64String("R0lGODlhBgAFAIEAAMg8tAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACQAAACwAAAAABgAFAAAIDAABCBxIsKDBgwIDAgAh+QQBDwABACwAAAAABgAFAIEoZCgAAAAAAAAAAAAIDAABCBxIsKDBgwIDAgA7");
        // Include 0x3b in data outside and inside blocks; neither is a structural trailer.
        byte[] comment = [0x21, 0xfe, 3, 0x3b, 4, 5, 0];
        gif = [.. gif.Take(gif.Length - 1), .. comment, 0x3b];
        byte[] tailed = [.. gif, 0x86, 0x3b, 0xff, 1, 2, 3];
        string root = Directory.CreateDirectory(Path.Combine(output, "gif-content-match")).FullName;
        string path = Path.Combine(root, "original.gif");
        File.WriteAllBytes(path, gif);
        var matcher = new GifContentMatch();
        Require(Match(tailed), "Opaque suffix prevented an exact complete-GIF match.");
        Require(Identity(gif) != Identity(tailed), "Secondary GIF lookup changed the v1 file identity.");
        Require(Match(gif), "An unchanged GIF failed exact content matching.");

        byte[] timing = gif.ToArray();
        int gce = Find(gif, [0x21, 0xf9, 4]); timing[gce + 4]++;
        Require(!Match(timing), "Different frame delays were merged.");
        byte[] palette = gif.ToArray(); palette[13]++;
        Require(!Match(palette), "Different palette pixels were merged.");
        byte[] background = gif.ToArray(); background[11]++;
        Require(!Match(background), "Different logical-screen backgrounds were merged.");
        byte[] metadata = gif.ToArray(); metadata[metadata.Length - 4]++;
        Require(!Match(metadata), "Bytes inside the GIF were discarded as if they were an opaque suffix.");
        Require(!Match(gif.Take(gif.Length - 1).ToArray()), "A truncated GIF matched a complete one.");
        Require(!Match([.. gif, .. gif]), "A concatenated second GIF was ignored.");
        Require(!Match([.. gif, .. "GIF89"u8.ToArray()]), "A truncated second GIF was ignored.");
        File.WriteAllBytes(path, tailed);
        Require(Match(gif), "An existing suffixed original could not match an unsuffixed return.");
        Require(Match([.. gif, 5, 6, 7]), "Different opaque suffixes prevented an exact complete-GIF match.");
        File.WriteAllBytes(path, palette);
        Require(!Match(tailed), "A changed original reused its stale content fingerprint.");
        File.WriteAllBytes(path, gif);
        using (var original = File.OpenRead(path))
        using (var input = new MemoryStream(palette))
        {
            var filtered = new GifContentMatch();
            Require(filtered.Find(input, [(path, RuntimePrimitives.Revision(original.SafeFileHandle))], CancellationToken.None) is null &&
                filtered.ParsedCandidates == 0, "A different GIF prefix still triggered whole-file structural parsing.");
        }

        // Equal prefixes are not enough: differences after the 4 KiB filter
        // and a second GIF after a matching trailer must still be rejected.
        using (var large = new MemoryStream())
        {
            large.Write(gif, 0, gif.Length - 1);
            large.WriteByte(0x21); large.WriteByte(0xfe);
            for (int block = 0; block < 40; block++)
            {
                large.WriteByte(255);
                var content = Enumerable.Repeat((byte)block, 255).ToArray();
                large.Write(content, 0, content.Length);
            }
            large.WriteByte(0); large.WriteByte(0x3b);
            byte[] full = large.ToArray();
            File.WriteAllBytes(path, full);
            Require(Match([.. full, 17, 18]), "A large GIF failed full content matching after its prefix matched.");
            byte[] lateDifference = full.ToArray(); lateDifference[^5]++;
            Require(!Match(lateDifference), "Matching prefixes swallowed a difference beyond 4 KiB.");
            File.WriteAllBytes(path, [.. full, .. "GIF89"u8.ToArray()]);
            Require(!Match(full), "A candidate with a second truncated GIF passed the prefix filter as an exact match.");
        }
        File.WriteAllBytes(path, gif);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool stopped = false;
        try { Match(tailed, cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Require(stopped, "GIF content lookup ignored cancellation.");
        Console.WriteLine("Exact GIF content lookup passed: opaque suffixes both directions, unchanged v1 identities, timing/palette/background/extensions, truncation/concatenation, revisions and cancellation.");

        bool Match(byte[] bytes, CancellationToken token = default)
        {
            using var original = File.OpenRead(path);
            string revision = RuntimePrimitives.Revision(original.SafeFileHandle);
            using var input = new MemoryStream(bytes);
            return matcher.Find(input, [(path, revision)], token) == path;
        }
        static string? Identity(byte[] bytes)
        {
            using var input = new MemoryStream(bytes);
            return ResourceIdentityV1.TryRead(input, CancellationToken.None);
        }
        static int Find(byte[] bytes, byte[] sequence)
        {
            for (int i = 0; i <= bytes.Length - sequence.Length; i++)
                if (bytes.AsSpan(i, sequence.Length).SequenceEqual(sequence)) return i;
            throw new InvalidOperationException("Fixture is missing its graphic control extension.");
        }
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
