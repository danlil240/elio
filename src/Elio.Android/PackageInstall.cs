using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Elio.Core;

namespace Elio.Android;

/// <summary>
/// Hands a newer Elio to Android, which shows its own question and replaces the app if the user agrees. Android takes
/// only a package signed with the key of the one that is installed, and it ends the running app to replace it, which is
/// why this is only ever started by the user.
/// </summary>
internal static class PackageInstall
{
    private static TaskCompletionSource<string?>? _answer;

    /// <summary>Installs a package. Gives what went wrong, or null if the user said no or nothing did.</summary>
    public static async Task<string?> InstallAsync(string path)
    {
        Context context = global::Android.App.Application.Context;
        if (context.PackageManager?.PackageInstaller is not { } installer) return L.T("Elio cannot update itself on this system.");

        // A question that is still open is about a session this one takes the place of.
        _answer?.TrySetResult(null);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = answer;
        try
        {
            await Task.Run(() => Commit(context, installer, path));
        }
        catch (Exception ex) when (ex is IOException or Java.Lang.Throwable or UnauthorizedAccessException)
        {
            return L.T("The new version could not be put in place: {0}", ex.Message);
        }

        return await answer.Task;
    }

    private static void Commit(Context context, PackageInstaller installer, string path)
    {
        // What an earlier try left takes room until it is given up.
        foreach (PackageInstaller.SessionInfo old in installer.MySessions) installer.AbandonSession(old.SessionId);

        long size = new FileInfo(path).Length;
        var wanted = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
        wanted.SetAppPackageName(context.PackageName);
        wanted.SetSize(size);

        int id = installer.CreateSession(wanted);
        using PackageInstaller.Session session = installer.OpenSession(id);
        using (Stream target = session.OpenWrite("elio.apk", 0, size))
        using (FileStream source = File.OpenRead(path))
        {
            source.CopyTo(target);
        }

        // Android writes its answer into the intent, so it has to be one that can be written to. It names its receiver,
        // which no other app can reach.
        PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) flags |= PendingIntentFlags.Mutable;
        PendingIntent answer = PendingIntent.GetBroadcast(context, id, new Intent(context, typeof(PackageInstallAnswer)), flags)!;
        session.Commit(answer.IntentSender);
    }

    /// <summary>Whether the network in use counts what goes over it, as a mobile one mostly does.</summary>
    public static bool OnMeteredNetwork() =>
        global::Android.App.Application.Context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager network || network.IsActiveNetworkMetered;

    internal static void Answer(Intent intent)
    {
        var status = (PackageInstallStatus)intent.GetIntExtra(PackageInstaller.ExtraStatus, (int)PackageInstallStatus.Failure);
        switch (status)
        {
            case PackageInstallStatus.PendingUserAction:
                // The user has just pressed the button, so Elio is in front. If they left meanwhile, the button is still there.
#pragma warning disable CA1422 // The typed way to read it came with Android 13, and this one still works there.
                if (intent.GetParcelableExtra(Intent.ExtraIntent) is Intent question && MainActivity.Current is { } activity) activity.StartActivity(question);
#pragma warning restore CA1422
                else _answer?.TrySetResult(null);
                break;
            case PackageInstallStatus.Success:
            case PackageInstallStatus.FailureAborted:
                _answer?.TrySetResult(null);
                break;
            default:
                string why = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage) ?? status.ToString();
                _answer?.TrySetResult(L.T("The new version could not be put in place: {0}", why));
                break;
        }
    }
}

/// <summary>Where Android says how an installation goes on: that it has a question for the user, and how it ended.</summary>
[BroadcastReceiver(Exported = false)]
internal sealed class PackageInstallAnswer : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent is not null) PackageInstall.Answer(intent);
    }
}
