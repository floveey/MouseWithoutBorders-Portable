// Licensed under the MIT license.
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// Existing UI tests assert English captions and construct forms directly, bypassing
/// Program's language load from preferences (whose default is Simplified Chinese).
/// Pin the test process to English; UiLanguageTests switch languages explicitly and
/// restore English afterwards.
/// </summary>
[TestClass]
public sealed class TestAssemblySetup
{
    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        _ = context;
        UiLanguage.SetLanguage(UiLanguage.English);
    }
}
