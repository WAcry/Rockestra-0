namespace Rockestra.Core;

internal static class RolloutHash
{
    public static int ComputeBucket100(string salt, string subject)
        => (int)(ComputeFnv1a64(salt, subject) % 100);

    private static ulong ComputeFnv1a64(string salt, string subject)
    {
        const ulong offset = 14695981039346656037;

        var hash = offset;
        hash = Add(hash, salt);
        hash = Add(hash, "|");
        hash = Add(hash, subject);
        return hash;
    }

    private static ulong Add(ulong hash, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)c;
            hash *= 1099511628211;
            hash ^= (byte)(c >> 8);
            hash *= 1099511628211;
        }

        return hash;
    }
}

