namespace Faro.Tests.Shared;

/// <summary>
/// Scales randomized corruption tests. CI runs them at 1x on every push; the nightly workflow
/// sets <c>FARO_FUZZ_MULTIPLIER=10</c>.
/// </summary>
internal static class FuzzSettings
{
    internal static int Multiplier =>
        int.TryParse(Environment.GetEnvironmentVariable("FARO_FUZZ_MULTIPLIER"), out int value) && value > 0 ? value : 1;
}
