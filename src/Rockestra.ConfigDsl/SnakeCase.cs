using System.Text;

namespace Rockestra.ConfigDsl;

public static class SnakeCase
{
    public static string Convert(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(name.Length + Math.Min(2, name.Length / 2));

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (c == '_')
            {
                sb.Append('_');
                continue;
            }

            if (!char.IsUpper(c))
            {
                sb.Append(c);
                continue;
            }

            if (i > 0 && sb[^1] != '_')
            {
                var prev = name[i - 1];
                var nextIsLower = i + 1 < name.Length && char.IsLower(name[i + 1]);

                if (char.IsLower(prev) || nextIsLower)
                {
                    sb.Append('_');
                }
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }
}
