using DeepSeekHarnessLauncher;
using static DeepSeekHarnessLauncher.LauncherStartupPolicy;

// Optional UI Automation entry. Never reads launcher settings or starts DSH.
if (args.Length == 2 && args[0] == "--dialog")
{
    var thread = new Thread(() =>
    {
        Application.EnableVisualStyles();
        bool missingRoot = args[1] == "root";
        var problem = LauncherBootRecovery.MissingRuntime(missingRoot ? null : "fixture", null);
        var response = LauncherBootRecovery.Ask(problem, missingRoot, out _);
        Console.WriteLine(response);
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    return;
}

int checks = 0;
void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException(name);
    checks++;
}

Check(OfferMigration(false, false, false), "first interactive start");
Check(!OfferMigration(false, false, true), "ordinary start after defer");
Check(!OfferMigration(false, true, false), "silent start does not consume welcome");
Check(OfferMigration(true, true, true), "explicit migration overrides silent preference");
Check(ContinueAfterMigration(false, true), "resume startup on defer");
Check(!ContinueAfterMigration(true, true), "explicit migration never starts service on defer");
Check(!ContinueAfterMigration(false, false), "successful transfer stays stopped");
Check(AcceptObservation(8, 8, false, false, false, false), "same generation");
Check(!AcceptObservation(8, 9, false, false, false, false), "stale generation");
Check(!AcceptObservation(8, 8, true, false, false, false), "exit");
Check(!AcceptObservation(8, 8, false, true, false, false), "restart");
Check(!AcceptObservation(8, 8, false, false, true, false), "update");
Check(!AcceptObservation(8, 8, false, false, false, true), "migration");
Check(SamplesBeforeTransition(false, true) > 2, "busy HTTP handler");
Check(SamplesBeforeTransition(false, false) == 2, "lost listener");
Check(SamplesBeforeTransition(true, true) == 2, "listener recovered");
Check(LauncherBootRecovery.MissingRuntime(null, null).Contains("Harness"), "missing DSH before Node");
Check(LauncherBootRecovery.MissingRuntime("root", null).Contains("Node.js"), "missing Node");
Check(LauncherBootRecovery.MissingRuntime("root", "node") == null, "valid runtime");
Check(!LauncherBootRecovery.ValidRoot(null) && !LauncherBootRecovery.ValidRoot("."), "reject invalid roots");
var fixture = Path.Combine(AppContext.BaseDirectory, "root-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
try
{
    Directory.CreateDirectory(Path.Combine(fixture, ".dsh"));
    Check(!LauncherBootRecovery.ValidRoot(fixture), "data alone can migrate but cannot start");
    string lib = Path.Combine(fixture, "node_modules", "@deepseek-ai", "dsh", "lib");
    Directory.CreateDirectory(lib);
    File.WriteAllText(Path.Combine(lib, "bin.js"), "");
    Check(LauncherBootRecovery.ValidRoot(fixture), "selected runtime can retry");
}
finally { Directory.Delete(fixture, true); }
Console.WriteLine($"PASS {checks} launcher startup recovery checks");
