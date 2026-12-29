using System.Text.RegularExpressions;

namespace Heimdall.Host.Security;

public sealed class FirebaseOptions
{
    public bool Enabled { get; set; }
    public bool GoogleEnabled { get; set; }
    public string ProjectId { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string AppId { get; set; } = "";
    public string AuthDomain => ProjectId + ".firebaseapp.com";
    public string LoginProvider => "Firebase:" + ProjectId;
    public const string StepUpScheme = "Heimdall.FirebaseStepUp";
    public const string LinkPrefix = "Firebase:";
    public const int AbsoluteSessionHours = 8;

    public void Validate()
    {
        if (!Enabled) return;
        if (!Regex.IsMatch(ProjectId, "^[a-z][a-z0-9-]{4,28}[a-z0-9]$") ||
            !Regex.IsMatch(ApiKey, "^[A-Za-z0-9_-]{20,100}$") ||
            (GoogleEnabled && !Regex.IsMatch(AppId, "^1:[0-9]+:web:[a-fA-F0-9]+$")))
            throw new InvalidOperationException("Firebase: supply the dedicated project ID, web API key and (for Google) web app ID.");
    }
}
