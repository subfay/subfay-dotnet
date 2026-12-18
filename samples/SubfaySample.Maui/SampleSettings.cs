using SubfayEnvironment = Subfay.Environment;

namespace SubfaySample;

/// <summary>
/// What the Configure screen starts with. Put your own publishable key here (or
/// type it on the screen). Only pk_ keys: an sk_ key must never ship in an app.
/// </summary>
public static class SampleSettings
{
    /// <summary>Dashboard → your app → API keys. pk_test_ = Sandbox, pk_live_ = Production.</summary>
    public const string ApiKey = "pk_test_your_key_here";

    public const SubfayEnvironment Environment = SubfayEnvironment.Sandbox;

    /// <summary>Leave empty for Subfay's API; set it to point at your own Subfay server.</summary>
    public const string BaseUrl = "";
}
