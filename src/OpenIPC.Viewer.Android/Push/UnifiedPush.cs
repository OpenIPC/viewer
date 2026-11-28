namespace OpenIPC.Viewer.Android.Push;

// The UnifiedPush Android protocol, spelled out (unifiedpush.org/developers/spec/android, AND_3).
// It is nothing but intents between two apps, which is why the app speaks it directly instead of
// binding the Kotlin connector library: one receiver, one empty service and a handful of strings.
internal static class UnifiedPush
{
    // Connector -> distributor.
    public const string ActionRegister = "org.unifiedpush.android.distributor.REGISTER";
    public const string ActionUnregister = "org.unifiedpush.android.distributor.UNREGISTER";
    public const string ActionMessageAck = "org.unifiedpush.android.distributor.MESSAGE_ACK";

    // Distributor -> connector.
    public const string ActionNewEndpoint = "org.unifiedpush.android.connector.NEW_ENDPOINT";
    public const string ActionRegistrationFailed = "org.unifiedpush.android.connector.REGISTRATION_FAILED";
    public const string ActionUnregistered = "org.unifiedpush.android.connector.UNREGISTERED";
    public const string ActionMessage = "org.unifiedpush.android.connector.MESSAGE";
    public const string ActionTempUnavailable = "org.unifiedpush.android.connector.TEMP_UNAVAILABLE";

    // The distributor may bind this for a few seconds to lift the app to foreground importance
    // while it handles a message. The connector must expose it; it does nothing else.
    public const string ActionRaiseToForeground = "org.unifiedpush.android.connector.RAISE_TO_FOREGROUND";

    public const string ExtraToken = "token";
    public const string ExtraEndpoint = "endpoint";
    public const string ExtraBytesMessage = "bytesMessage";
    public const string ExtraId = "id";
    public const string ExtraReason = "reason";
    public const string ExtraMessage = "message";
    public const string ExtraPendingIntent = "pi";

    // AND_2 distributors (older ntfy among them) identify the app by this, and want the feature
    // flag before they deliver a byte array rather than a string. AND_3 ones ignore both.
    public const string ExtraApplication = "application";
    public const string ExtraFeatures = "features";
    public const string FeatureBytesMessage = "org.unifiedpush.android.distributor.feature.BYTES_MESSAGE";
}
