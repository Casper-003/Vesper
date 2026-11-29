using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace Vesper.App;

public sealed record ShellNavigationRequest(string Key, MainWindow Host, string? SongId = null,
    string? EntityId = null, bool IsAlbum = false,
    SlideNavigationTransitionEffect TransitionEffect = SlideNavigationTransitionEffect.FromBottom,
    int VerticalDirection = 0);

public sealed partial class ShellPage : Page
{
    public ShellPage() => InitializeComponent();
    public string PageKey { get; private set; } = "";
    internal ShellNavigationRequest? Request { get; private set; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not ShellNavigationRequest request) return;
        Request = request;
        PageKey = request.Key;
        request.Host.AttachPageContent(this, request.Key, request.SongId, request.EntityId, request.IsAlbum);
    }
}
