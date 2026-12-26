namespace DeepSeekHarnessLauncher
{
    internal static class LauncherStartupPolicy
    {
        internal static bool OfferMigration(bool explicitRequest, bool background, bool alreadySeen)
            => explicitRequest || (!background && !alreadySeen);

        internal static bool ContinueAfterMigration(bool explicitRequest, bool userDeferred)
            => !explicitRequest && userDeferred;

        internal static bool AcceptObservation(int observedGeneration, int currentGeneration,
            bool exiting, bool starting, bool updating, bool migrating)
            => observedGeneration == currentGeneration && !exiting && !starting && !updating && !migrating;

        // A busy local HTTP handler can miss several 900 ms probes while the same
        // DSH process still owns the listener. A real process exit has its own event.
        internal static int SamplesBeforeTransition(bool running, bool listenerStillDsh)
            => !running && listenerStillDsh ? 6 : 2;
    }
}
