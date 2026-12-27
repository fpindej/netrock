using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>
/// Reads and changes the runtime switch that turns the assistant on and off without a redeploy.
/// The switch never overrides the environment: when the environment disables the assistant or no
/// provider is configured, it stays unavailable whatever the switch says.
/// </summary>
public interface IAssistantSettingsService
{
    /// <summary>
    /// Returns the switch, the environment state and the resulting availability for administrators.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current assistant settings.</returns>
    Task<AssistantSettingsOutput> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads the switch fresh from the database. Fails closed: a missing row or a read failure means off.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> only when the stored switch is on.</returns>
    Task<bool> IsTurnedOnAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Turns the switch on or off and audits a change. Turning it on is refused while the environment
    /// disables the assistant or no provider is configured.
    /// </summary>
    /// <param name="callerUserId">The administrator making the change.</param>
    /// <param name="isEnabled">The new switch state.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or the reason the assistant cannot be turned on.</returns>
    Task<Result> SetEnabledAsync(Guid callerUserId, bool isEnabled, CancellationToken cancellationToken);

    /// <summary>Apply a provider, credential or budget change without changing the switch.</summary>
    Task<Result> ConfigureAsync(Guid actor, AssistantConfigurationInput input, CancellationToken ct);

    /// <summary>
    /// Reserve an explicitly selected model and credential source for the admitted workspace membership. Refused
    /// outside a workspace request.
    /// </summary>
    Task<Result> ReserveAsync(AssistantQuestionInput question, CancellationToken ct);

    /// <summary>
    /// Bind the saved shared connection for the platform connection test and reserve the deployment total and the
    /// caller's deployment-wide counter in one transaction that rechecks the session and the caller's current
    /// assistant settings permission from the database. Takes no input: never a caller's provider, model, personal
    /// key, history, membership or workspace counter. Refused outside a platform request and while the server
    /// configuration or the runtime switch is off or the saved connection has no credential.
    /// </summary>
    Task<Result> ReserveConnectionTestAsync(CancellationToken ct);

    /// <summary>
    /// Reads the admitted workspace member's availability without querying operator usage or exposing the catalog.
    /// Unavailable outside a workspace request.
    /// </summary>
    Task<AssistantStatusOutput> GetStatusAsync(CancellationToken ct);
}
