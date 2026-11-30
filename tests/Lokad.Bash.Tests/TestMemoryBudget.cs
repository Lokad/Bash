namespace Lokad.Bash.Tests;

internal static class TestMemoryBudget
{
    // General fixtures leave ample room; exhaustion tests choose their own allowance.
    public const long DefaultBytes = 1024L * 1024 * 1024;
    public const long EvaluationBytes = 128L * 1024 * 1024;
    public const long FunctionFormattingBytes = 64L * 1024 * 1024;
    public const long TextToolBytes = 256L * 1024 * 1024;

    // Coarse namespace charge for the default BASH_VERSION slot, name, and 17-byte value.
    public const int BashVersionBindingBytes = 218;
    // The fixed BASH_VERSINFO cells are shared. Each namespace accounts for the slot and name.
    public const int BashVersionInfoBindingBytes = 154;
    public const int BashCommandBindingBytes = 152;
    // Slot and name plus the largest positive decimal shell identity.
    public const int BashPidBindingBytes = 212;
}
