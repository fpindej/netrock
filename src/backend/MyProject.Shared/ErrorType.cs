namespace MyProject.Shared;

/// <summary>
/// Categorizes failure results for HTTP status code mapping at the controller layer.
/// </summary>
public enum ErrorType
{
    /// <summary>Validation or business rule violation (400 Bad Request).</summary>
    Validation = 0,

    /// <summary>Authentication or token failure (401 Unauthorized).</summary>
    Unauthorized = 1,

    /// <summary>Requested resource not found (404 Not Found).</summary>
    NotFound = 2,

    /// <summary>Authenticated but insufficient privileges for this action (403 Forbidden).</summary>
    Forbidden = 3,

    /// <summary>
    /// An external dependency of the operation, such as an AI provider, failed, timed out or gave no usable
    /// result (424 Failed Dependency). Not a 502 or 503: clients read those as the API itself being down.
    /// </summary>
    DependencyFailed = 4,

    /// <summary>A concurrent change prevented the operation (409 Conflict).</summary>
    Conflict = 5
}
