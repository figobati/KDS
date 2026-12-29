namespace Kds.DbSetup.ViewModels;

using System.ComponentModel;
using System.Runtime.CompilerServices;

/// <summary>轻量 INotifyPropertyChanged 基类（MVVM 轻量，不强引 MVVM 框架）。</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>写入字段并在变化时发通知。</summary>
    /// <typeparam name="T">字段类型。</typeparam>
    /// <param name="field">字段引用。</param>
    /// <param name="value">新值。</param>
    /// <param name="propertyName">属性名（缺省取调用成员）。</param>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>发出属性变化通知。</summary>
    /// <param name="propertyName">属性名（缺省取调用成员）。</param>
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
