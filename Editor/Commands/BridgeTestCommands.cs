namespace NPTP.UnityBridge.Commands
{
    /// <summary>
    /// The project's tests. Runs are asynchronous by nature, so these commands start work and hand back
    /// an id; <c>test.status</c> reports on it. See <see cref="BridgeTestRunner"/> for why.
    /// </summary>
    internal static class BridgeTestCommands
    {
        [BridgeCommand("test.run", Mutating = true, TimeoutMilliseconds = 60000,
            Summary = "Start a test run and return its runId. Poll test.status for the result: a run spans " +
                      "many frames, and a PlayMode run reloads the domain.")]
        [BridgeArg("mode", Default = "EditMode", Summary = "EditMode or PlayMode.")]
        [BridgeArg("filter", Summary = "A test name or name prefix to run, for example MyNamespace.MyTests.")]
        [BridgeArg("tests", Type = "array", Summary = "Exact full test names to run.")]
        [BridgeArg("categories", Type = "array", Summary = "Only tests in these categories.")]
        [BridgeArg("assemblies", Type = "array", Summary = "Only tests in these test assemblies.")]
        [BridgeArg("force", Type = "boolean", Default = "false",
            Summary = "Start even though an earlier run is recorded as still going.")]
        [BridgeArg("keepStartScene", Type = "boolean", Default = "false",
            Summary = "Leave the project's play mode start scene override in place for a PlayMode run. " +
                      "By default it is cleared for the run and restored afterwards, because an override " +
                      "replaces the test runner's own scene and the run then never starts.")]
        public static Json Run(Json args)
        {
            return BridgeTestRunner.StartRun(
                args["mode"].AsString("EditMode"),
                args["filter"].AsString(),
                args["categories"].AsStringList(),
                args["assemblies"].AsStringList(),
                args["tests"].AsStringList(),
                args["force"].AsBool(false),
                args["keepStartScene"].AsBool(false));
        }

        [BridgeCommand("test.cancel", Mutating = true,
            Summary = "Abandon the current test run, and leave Play mode if a PlayMode run is stuck there. " +
                      "This Unity version's test API cannot stop a run, so this clears the record and gets " +
                      "the Editor back, rather than stopping the run politely.")]
        [BridgeArg("runId", Summary = "Defaults to the active run.")]
        [BridgeArg("exitPlayMode", Type = "boolean", Default = "true")]
        public static Json Cancel(Json args)
        {
            return BridgeTestRunner.Cancel(args["runId"].AsString(), args["exitPlayMode"].AsBool(true));
        }

        [BridgeCommand("test.status", MainThread = false,
            Summary = "Report on a test run: counts, failures, and whether it has finished. Answers without " +
                      "the main thread, so it works while tests are running.")]
        [BridgeArg("runId", Summary = "Defaults to the most recently started run.")]
        [BridgeArg("tests", Type = "boolean", Default = "false", Summary = "Include every individual test result.")]
        [BridgeArg("limit", Type = "integer", Default = "200")]
        public static Json Status(Json args)
        {
            return BridgeTestRunner.Status(
                args["runId"].AsString(),
                args["tests"].AsBool(false),
                args["limit"].AsInt(200));
        }

        [BridgeCommand("test.runs", MainThread = false, Summary = "List the test runs recorded this session.")]
        public static Json Runs(Json args)
        {
            return BridgeTestRunner.ListRuns();
        }

        [BridgeCommand("test.list", Summary = "Start retrieving the list of tests. Poll test.list_result.")]
        [BridgeArg("mode", Default = "EditMode", Summary = "EditMode or PlayMode.")]
        public static Json List(Json args)
        {
            return BridgeTestRunner.StartListing(args["mode"].AsString("EditMode"));
        }

        [BridgeCommand("test.list_result", MainThread = false,
            Summary = "The result of a test.list call, once the test framework has answered.")]
        [BridgeArg("listId", Summary = "Defaults to the most recent listing.")]
        public static Json ListResult(Json args)
        {
            return BridgeTestRunner.ListResult(args["listId"].AsString());
        }
    }
}
