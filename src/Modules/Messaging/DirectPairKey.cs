namespace Qahwa.Modules.Messaging;

/// <summary>
/// Canonical UUID ordering and formatting for 1:1 <c>direct_pair_key</c> values (73 chars: <c>low:high</c>).
/// </summary>
public static class DirectPairKey
{
    public static (Guid Low, Guid High) Order(Guid a, Guid b) =>
        string.CompareOrdinal(a.ToString("D"), b.ToString("D")) < 0 ? (a, b) : (b, a);

    public static string Format(Guid a, Guid b)
    {
        var (low, high) = Order(a, b);
        return $"{low:D}:{high:D}";
    }
}
