using Murmur.Platform.Windows;

internal static class InstanceCheck
{
    public static int Run()
    {
        Console.WriteLine("== single instance ==");
        var name = $"Murmur.InstanceCheck.{Guid.NewGuid():N}";
        var failures = 0;
        using var shown = new AutoResetEvent(false);

        using (var primary = new WindowsAppInstance(name))
        {
            failures += Check("first launch owns the instance", primary.IsPrimary);
            failures += Check("second launch does not own the instance", OnAnotherThread(() =>
            {
                using var second = new WindowsAppInstance(name);
                second.ActivateExisting();
                return !second.IsPrimary;
            }));
            primary.ListenForActivation(() => shown.Set());
            failures += Check("launch during startup is remembered", shown.WaitOne(3000));
            for (var i = 0; i < 3; i++)
            {
                failures += Check("repeated launch requests the existing window", OnAnotherThread(() =>
                {
                    using var second = new WindowsAppInstance(name);
                    second.ActivateExisting();
                    return !second.IsPrimary;
                }) && shown.WaitOne(3000));
            }
        }

        failures += Check("clean exit permits a new primary", OnAnotherThread(() =>
        {
            using var restarted = new WindowsAppInstance(name);
            return restarted.IsPrimary;
        }));

        // Keep a handle open while its owning thread exits to reproduce an abandoned
        // mutex, the state Windows leaves after the owning process crashes.
        Mutex? abandoned = null;
        try
        {
            OnAnotherThread(() =>
            {
                abandoned = new Mutex(false, name + ".Instance",
                    new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true });
                return abandoned.WaitOne(0);
            });
            using var recovered = new WindowsAppInstance(name);
            failures += Check("abandoned ownership permits restart", recovered.IsPrimary);
        }
        finally { abandoned?.Dispose(); }

        return failures;
    }

    private static bool OnAnotherThread(Func<bool> action)
    {
        var result = false;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception e) { failure = e; }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("Instance check did not finish.");
        if (failure is not null) throw new InvalidOperationException("Instance check failed.", failure);
        return result;
    }

    private static int Check(string label, bool passed)
    {
        Console.WriteLine($"  [{(passed ? "ok" : "FAIL")}] {label}");
        return passed ? 0 : 1;
    }
}
