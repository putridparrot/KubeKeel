namespace KubePilot.Utils;

/// <summary>
/// Tells a control's own value changes from the user's. FluentCombobox reports changes by itself (e.g. picking its
/// first option when its items arrive), which must not count as the user's choice. Wrap the control in an element
/// with <c>@onfocusin="gate.Focused" @onfocusout="gate.Blurred"</c> and act on a change only when
/// <see cref="IsUserEdit"/> is true.
/// </summary>
public sealed class UserEditGate
{
    // a click-selection can report its change just after focus leaves the control
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(600);

    private bool _focused;
    private DateTime _graceUntil;

    public void Focused() => _focused = true;

    public void Blurred()
    {
        _focused = false;
        _graceUntil = DateTime.UtcNow + Grace;
    }

    /// <summary>The user is (or was just now) in the control, so a change is theirs.</summary>
    public bool IsUserEdit => _focused || DateTime.UtcNow < _graceUntil;
}
