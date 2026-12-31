using Esi.Platform.Apps;
using Xunit;

namespace Esi.Tests;

/// <summary>
/// Fork addition: the service runs as LocalSystem, so user-scoped environment variables in
/// the app catalog and the default file roots must resolve against the console user's
/// profile rather than systemprofile.
/// </summary>
public sealed class InteractiveUserProfileTests
{
    [Fact]
    public void LocalAppData_resolves_against_the_given_profile()
    {
        var expanded = InteractiveUserProfile.ExpandWithProfile(
            @"%LOCALAPPDATA%\Programs\Microsoft VS Code\Code.exe", @"D:\Users\alice");

        Assert.Equal(
            @"D:\Users\alice\AppData\Local\Programs\Microsoft VS Code\Code.exe",
            expanded);
    }

    [Fact]
    public void Roaming_and_profile_tokens_resolve()
    {
        Assert.Equal(
            @"C:\Users\bob\AppData\Roaming\Spotify\Spotify.exe",
            InteractiveUserProfile.ExpandWithProfile(@"%APPDATA%\Spotify\Spotify.exe", @"C:\Users\bob"));
        Assert.Equal(
            @"C:\Users\bob\Desktop",
            InteractiveUserProfile.ExpandWithProfile(@"%USERPROFILE%\Desktop", @"C:\Users\bob"));
    }

    [Fact]
    public void Tokens_are_case_insensitive_and_plain_paths_pass_through()
    {
        Assert.Equal(
            @"C:\Users\bob\AppData\Local\Discord\Update.exe",
            InteractiveUserProfile.ExpandWithProfile(@"%localappdata%\Discord\Update.exe", @"C:\Users\bob"));
        Assert.Equal(
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            InteractiveUserProfile.ExpandWithProfile(@"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Users\bob"));
        Assert.Equal(
            "ms-settings:",
            InteractiveUserProfile.ExpandWithProfile("ms-settings:", @"C:\Users\bob"));
    }
}
