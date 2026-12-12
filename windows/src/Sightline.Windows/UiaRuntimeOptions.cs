using FlaUI.UIA3;

namespace Sightline.Windows;

public sealed record UiaRuntimeOptions(
    TimeSpan ConnectionTimeout,
    TimeSpan TransactionTimeout,
    TimeSpan? AttachTimeout = null)
{
    public static UiaRuntimeOptions Default { get; } =
        new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

    // Bounds only the observer's FlaUI Attach/GetMainWindow phase (see
    // FlaUiDesktopObserver). A hung UIA provider can block that phase
    // indefinitely, unlike the connection/transaction timeouts above which
    // FlaUI applies per provider call after attach succeeds.
    public TimeSpan EffectiveAttachTimeout => AttachTimeout ?? TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (ConnectionTimeout < TimeSpan.FromMilliseconds(250) ||
            ConnectionTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(ConnectionTimeout));

        if (TransactionTimeout < TimeSpan.FromMilliseconds(500) ||
            TransactionTimeout > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(TransactionTimeout));

        if (EffectiveAttachTimeout < TimeSpan.FromMilliseconds(250) ||
            EffectiveAttachTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(AttachTimeout));
    }
}

internal static class FlaUiAutomationFactory
{
    public static UIA3Automation Create(UiaRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var automation = new UIA3Automation
        {
            ConnectionTimeout = options.ConnectionTimeout,
            TransactionTimeout = options.TransactionTimeout,
        };
        return automation;
    }
}
