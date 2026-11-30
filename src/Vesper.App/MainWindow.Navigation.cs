using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;

namespace Vesper.App;

public sealed partial class MainWindow
{
    private const float BrowserCardSlideDistance = 64f;
    private readonly SlideNavigationTransitionInfo shellHorizontalTransition = new()
    {
        Effect = SlideNavigationTransitionEffect.FromRight
    };
    private readonly SuppressNavigationTransitionInfo shellSuppressTransition = new();
    private bool browserCardTranslationEnabled;
    private int browserCardTransitionRevision;
    private int? pendingBrowserCardVerticalDirection;
    private int lastBrowserCardVerticalDirection;

    private static bool IsDetailRequest(ShellNavigationRequest? request) =>
        request is { SongId: not null } or { EntityId: not null };

    private static int RootPageRank(string key) => key switch
    {
        "搜索" => 0,
        "首页" => 1,
        "收藏" => 2,
        "曲库" => 3,
        "创作" => 4,
        "设置" => 5,
        _ => int.MinValue
    };

    private static int ComputeVerticalDirection(ShellNavigationRequest? from, ShellNavigationRequest incoming)
    {
        if (from is null) return 0;
        if (IsDetailRequest(from)) return 1;
        int fromRank = RootPageRank(from.Key);
        int toRank = RootPageRank(incoming.Key);
        if (fromRank != int.MinValue && toRank != int.MinValue)
            return toRank >= fromRank ? 1 : -1;
        return string.CompareOrdinal(incoming.Key, from.Key) >= 0 ? 1 : -1;
    }

    private void InitializeBrowserCardTransition() => EnsureBrowserCardTranslation();

    private void EnsureBrowserCardTranslation()
    {
        if (closed || browserCardTranslationEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(BrowserCard, true);
        var visual = ElementCompositionPreview.GetElementVisual(BrowserCard);
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        browserCardTranslationEnabled = true;
    }

    private void ResetBrowserCardTransition()
    {
        browserCardTransitionRevision++;
        if (closed || !browserCardTranslationEnabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(BrowserCard);
        visual.StopAnimation("Translation.Y");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Opacity = 1f;
    }

    private void ApplyPendingBrowserCardTransition()
    {
        int? direction = pendingBrowserCardVerticalDirection;
        pendingBrowserCardVerticalDirection = null;
        if (direction is not int dir || dir == 0)
        {
            ResetBrowserCardTransition();
            return;
        }
        lastBrowserCardVerticalDirection = dir;
        if (closed || !ready || !systemUi.AnimationsEnabled)
        {
            ResetBrowserCardTransition();
            return;
        }
        EnsureBrowserCardTranslation();
        int revision = ++browserCardTransitionRevision;
        var visual = ElementCompositionPreview.GetElementVisual(BrowserCard);
        visual.StopAnimation("Translation.Y");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", new Vector3(0, dir * BrowserCardSlideDistance, 0));
        visual.Opacity = 0.15f;

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0, dir * BrowserCardSlideDistance);
        slide.InsertKeyFrame(1, 0f, easing);
        slide.Duration = TimeSpan.FromMilliseconds(240);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0.15f);
        fade.InsertKeyFrame(1, 1f, easing);
        fade.Duration = TimeSpan.FromMilliseconds(160);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation.Y", slide);
        visual.StartAnimation("Opacity", fade);
        void OnBatchCompleted(object? _, CompositionBatchCompletedEventArgs __)
        {
            batch.Completed -= OnBatchCompleted;
            if (closed) return;
            batch.Dispose();
            if (revision != browserCardTransitionRevision) return;
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
        }
        batch.Completed += OnBatchCompleted;
        batch.End();
    }

    private bool NavigateShell(ShellNavigationRequest request, bool fromSidebar = false)
    {
        string? current = (ContentFrame.Content as ShellPage)?.PageKey;
        if (closed) return false;
        if (current == request.Key) { CancelPagePreparation(); return false; }
        if (NeedsPagePreparation(request))
        { BeginPagePreparation(request, () => NavigatePreparedShell(request)); return true; }
        CancelPagePreparation();
        return NavigatePreparedShell(request);
    }

    private bool NavigatePreparedShell(ShellNavigationRequest request)
    {
        if (IsDetailRequest(request))
        {
            ResetBrowserCardTransition();
            pendingBrowserCardVerticalDirection = null;
            lastBrowserCardVerticalDirection = 0;
            return ContentFrame.Navigate(typeof(ShellPage), request, shellHorizontalTransition);
        }

        var currentRequest = (ContentFrame.Content as ShellPage)?.Request;
        int dir = ComputeVerticalDirection(currentRequest, request);
        var tracked = request with { VerticalDirection = dir == 0 ? 1 : dir };
        pendingBrowserCardVerticalDirection = ready && dir != 0 ? dir : null;
        if (dir == 0) lastBrowserCardVerticalDirection = 0;
        return ContentFrame.Navigate(typeof(ShellPage), tracked, shellSuppressTransition);
    }

    private bool GoShellBack()
    {
        CancelPagePreparation();
        if (closed || !ContentFrame.CanGoBack) return false;
        var leaving = (ContentFrame.Content as ShellPage)?.Request;
        if (ContentFrame.BackStack.Last().Parameter is ShellNavigationRequest target && NeedsPagePreparation(target))
        {
            BeginPagePreparation(target, () =>
            {
                if (!ContentFrame.CanGoBack || !ReferenceEquals(ContentFrame.BackStack.Last().Parameter, target)) return false;
                return ExecuteGoBack(leaving);
            });
            return true;
        }
        return ExecuteGoBack(leaving);
    }

    private bool ExecuteGoBack(ShellNavigationRequest? leaving)
    {
        if (IsDetailRequest(leaving))
        {
            ResetBrowserCardTransition();
            pendingBrowserCardVerticalDirection = null;
            lastBrowserCardVerticalDirection = 0;
            ContentFrame.GoBack(shellHorizontalTransition);
            return true;
        }

        int reverseDir = -(leaving?.VerticalDirection is -1 ? -1 : 1);
        pendingBrowserCardVerticalDirection = ready ? reverseDir : null;
        ContentFrame.GoBack(shellSuppressTransition);
        return true;
    }

    private bool GoShellForward()
    {
        CancelPagePreparation();
        if (closed || !ContentFrame.CanGoForward) return false;
        var target = ContentFrame.ForwardStack.Last().Parameter as ShellNavigationRequest;
        if (target is not null && NeedsPagePreparation(target))
        {
            BeginPagePreparation(target, () =>
            {
                if (!ContentFrame.CanGoForward || !ReferenceEquals(ContentFrame.ForwardStack.Last().Parameter, target)) return false;
                return ExecuteGoForward(target);
            });
            return true;
        }
        return ExecuteGoForward(target);
    }

    private bool ExecuteGoForward(ShellNavigationRequest? target)
    {
        if (IsDetailRequest(target))
        {
            ResetBrowserCardTransition();
            pendingBrowserCardVerticalDirection = null;
            lastBrowserCardVerticalDirection = 0;
            ContentFrame.GoForward();
            return true;
        }

        int dir = target?.VerticalDirection is -1 ? -1 : 1;
        pendingBrowserCardVerticalDirection = ready ? dir : null;
        ContentFrame.GoForward();
        return true;
    }
}
