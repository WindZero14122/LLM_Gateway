using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed class DeferredSectionState : INotifyPropertyChanged
{
    private bool _isLoaded;
    private Visibility _sectionVisibility = Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoaded
    {
        get => _isLoaded;
        private set
        {
            if (_isLoaded == value) return;
            _isLoaded = value;
            OnPropertyChanged();
        }
    }

    public Visibility SectionVisibility
    {
        get => _sectionVisibility;
        private set
        {
            if (_sectionVisibility == value) return;
            _sectionVisibility = value;
            OnPropertyChanged();
        }
    }

    public void SetVisible(bool visible)
    {
        if (visible)
        {
            EnsureLoaded();
            SectionVisibility = Visibility.Visible;
            return;
        }

        SectionVisibility = Visibility.Collapsed;
    }

    internal void EnsureLoaded() => IsLoaded = true;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
