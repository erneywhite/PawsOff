using System.Windows;
using System.Windows.Controls;

namespace PawsOff.App.Views;

/// <summary>
/// PIN только набирают. Скопированный PIN остался бы в буфере обмена, а его читает любая программа, в отличие от
/// нажатий: окно запущено с полными правами, и программе без них Windows его клавиши не показывает.
/// </summary>
public static class PinField
{
    public static void TypeOnly(params PasswordBox[] fields)
    {
        foreach (var field in fields)
        {
            // Сюда попадают и Ctrl+V, и Shift+Insert, и перетаскивание.
            DataObject.AddPastingHandler(field, (_, e) => e.CancelCommand());
            field.ContextMenu = null;
        }
    }
}
