using MouseGesture.Core.Actions;

namespace MouseGesture.App.ViewModels;

/// <summary>A wheel click choice; <see cref="Action"/> is null for "none" (ComboBox can't hold null items).</summary>
public sealed record MiddleClickOption(IGestureAction? Action, string Display)
{
    public static MiddleClickOption None { get; } = new(null, "(없음)");
}
