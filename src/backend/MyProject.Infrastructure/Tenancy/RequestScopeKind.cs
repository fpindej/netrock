namespace MyProject.Infrastructure.Tenancy;

/// <summary>Which authority an HTTP operation may use. No HTTP operation can select the system scope.</summary>
public enum RequestScopeKind
{
    /// <summary>May run without authentication, including credential exchanges.</summary>
    Public = 1,

    /// <summary>Acts on the signed-in account.</summary>
    Account,

    /// <summary>Requires an explicit platform permission.</summary>
    Platform,

    /// <summary>Needs the existing single-installation services until workspace cutover.</summary>
    Legacy
}
