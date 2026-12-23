using System.Text.RegularExpressions;

/// <summary>
/// SE-2911: the medical room and survival kit subtypes whose definition forbids respawning, such as the refill
/// stations. Vanilla gives such a block no respawn component, so a client that picks it on the respawn screen crashes
/// in MySession.SetCameraController once the block streams in. The converter lists no respawn point there. Uses only
/// the BCL: the self-test runs without a game install.
/// </summary>
internal static class RespawnRooms
{
    // The vanilla refill stations, in case a definition file is missing; the game content adds them again.
    private static readonly HashSet<string> NoRespawn = new(StringComparer.Ordinal)
    {
        "InsetRefillStation",
        "LargeRefillStation",
        "SmallRefillStation",
    };

    private static readonly Regex Definition = new(
        "<Definition\\b.*?</Definition>",
        RegexOptions.Singleline | RegexOptions.Compiled
    );
    private static readonly Regex Forbidden = new(
        "<RespawnAllowed>\\s*false\\s*</RespawnAllowed>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );
    private static readonly Regex Subtype = new(
        "<SubtypeId>([^<]+)</SubtypeId>|\\bSubtype(?:Id)?=\"([^\"]+)\"",
        RegexOptions.Compiled
    );

    /// <summary>Adds the no-respawn subtypes of one definitions file (vanilla or a mod's).</summary>
    internal static void AddDefinitions(string definitions)
    {
        foreach (Match definition in Definition.Matches(definitions))
            if (
                Forbidden.IsMatch(definition.Value)
                && Subtype.Match(definition.Value) is { Success: true } subtype
            )
                NoRespawn.Add(
                    (subtype.Groups[1].Success ? subtype.Groups[1] : subtype.Groups[2]).Value.Trim()
                );
    }

    internal static bool Allows(string? subtype) => subtype == null || !NoRespawn.Contains(subtype);

    /// <summary><c>MagnetarWorld --self-test</c>, run by Build/release.sh.</summary>
    internal static int SelfTest()
    {
        AddDefinitions(
            """
            <Definitions><CubeBlocks>
              <Definition xsi:type="MyObjectBuilder_MedicalRoomDefinition">
                <Id><TypeId>MedicalRoom</TypeId><SubtypeId>ModRefill</SubtypeId></Id>
                <RespawnAllowed>false</RespawnAllowed>
              </Definition>
              <Definition xsi:type="MyObjectBuilder_MedicalRoomDefinition">
                <Id><TypeId>MedicalRoom</TypeId><SubtypeId>ModMedbay</SubtypeId></Id>
                <RespawnAllowed>true</RespawnAllowed>
              </Definition>
            </CubeBlocks></Definitions>
            """
        );
        (string Subtype, bool Allowed)[] cases =
        [
            ("LargeRefillStation", false),
            ("ModRefill", false),
            ("ModMedbay", true),
            ("LargeMedicalRoom", true),
            ("SurvivalKitLarge", true),
        ];
        int failed = 0;
        foreach ((string subtype, bool allowed) in cases)
            if (Allows(subtype) != allowed)
            {
                Console.Error.WriteLine(
                    $"self-test respawn-rooms FAILED: {subtype} allowed {Allows(subtype)}, want {allowed}"
                );
                failed++;
            }
        Console.WriteLine(failed == 0 ? "self-test respawn-rooms ok" : "self-test failed");
        return failed == 0 ? 0 : 1;
    }
}
