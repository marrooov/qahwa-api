namespace Qahwa.Modules.Social;
public static class CanonicalPair { public static (Guid Low, Guid High) Order(Guid a, Guid b) => string.CompareOrdinal(a.ToString("D"), b.ToString("D")) < 0 ? (a,b) : (b,a); }
