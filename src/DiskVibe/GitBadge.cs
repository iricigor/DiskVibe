using System.Windows.Media;
using DiskVibe.Core;

namespace DiskVibe;

internal static class GitBadge
{
    internal static Brush Background(GitRemoteStatus status) => status switch
    {
        GitRemoteStatus.Configured => Brushes.RoyalBlue,
        GitRemoteStatus.None => Brushes.LightGray,
        _ => Brushes.SlateGray
    };
    internal static Brush Foreground(GitRemoteStatus status) => status == GitRemoteStatus.None ? Brushes.DarkSlateGray : Brushes.White;
}
