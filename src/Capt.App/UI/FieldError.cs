using System.Windows.Automation;
using System.Windows.Controls;

namespace Capt.App.UI;

internal static class FieldError
{
    internal static void Set(TextBox field, string? message)
    {
        AutomationProperties.SetHelpText(field, message ?? string.Empty);
        if (message is null)
            field.ClearValue(Control.BorderBrushProperty);
        else
            field.SetResourceReference(Control.BorderBrushProperty, "ErrorBrush");
    }
}
