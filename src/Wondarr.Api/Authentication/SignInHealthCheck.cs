using Microsoft.Extensions.Options;
using Wondarr.ActiveDirectory;
using Wondarr.Api.Authentication.DomainSignIn;
using Wondarr.Api.Authentication.ProxySignIn;
using Wondarr.Core.Configuration;
using Wondarr.Core.HealthCheck;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Says when domain or proxy sign-in is set up and does not work: people would only see the login page and not
/// why. A domain can stop accepting Wondarr's account by itself, for example by cleaning up unused computers.
/// </summary>
public sealed class SignInHealthCheck : IHealthCheck
{
    private readonly DomainSignInService _domain;
    private readonly ProxySignInService _proxy;
    private readonly IDomainClient _client;
    private readonly IOptionsMonitor<ServerOptions> _server;

    /// <summary>Initialises a new instance of the <see cref="SignInHealthCheck"/> class.</summary>
    public SignInHealthCheck(
        DomainSignInService domain,
        ProxySignInService proxy,
        IDomainClient client,
        IOptionsMonitor<ServerOptions> server)
    {
        _domain = domain;
        _proxy = proxy;
        _client = client;
        _server = server;
    }

    /// <inheritdoc />
    public string Name => nameof(SignInHealthCheck);

    /// <inheritdoc />
    public async Task<HealthCheck> CheckAsync(CancellationToken cancellationToken)
    {
        var domain = await _domain.GetAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await _proxy.GetAsync(cancellationToken).ConfigureAwait(false);

        if ((domain.Settings.Domain is not null || proxy.Settings.Enabled) && !ProxySignInService.IsAvailable(_server.CurrentValue))
        {
            return Problem(HealthCheckResult.Warning, "Domain and proxy sign-in are off because some callers skip the login. Require the login everywhere in Settings → General.");
        }

        if (proxy.Settings.Enabled && proxy.Key is null)
        {
            return Problem(HealthCheckResult.Error, "The proxy key cannot be read, as after restoring a backup on a new install. Open Settings → General and put the new key in the proxy.");
        }

        if (domain.Settings.Domain is not { } name)
        {
            return new HealthCheck(Name, HealthCheckResult.Ok, "Sign-in OK", null);
        }

        if (domain.Account is null)
        {
            return Problem(HealthCheckResult.Error, $"The password of Wondarr's account in {name} cannot be read, as after restoring a backup on a new install. Join the domain again in Settings → General.");
        }

        try
        {
            await _client.IdentifyAsync(domain.Target, domain.Account, cancellationToken).ConfigureAwait(false);

            // This runs regularly whether or not anybody is signed in, which makes it the place to try again.
            var after = await _domain.ReplaceCommandPasswordAsync(domain).ConfigureAwait(false);

            return after.Settings.PasswordFromCommand
                ? Problem(HealthCheckResult.Warning, $"{name} does not let Wondarr change the password from the command yet, so Windows sign-in waits. Wondarr keeps trying.")
                : new HealthCheck(Name, HealthCheckResult.Ok, "Sign-in OK", null);
        }
        catch (DomainException exception)
        {
            return exception.Failure switch
            {
                DomainFailure.Unreachable or DomainFailure.DomainNotFound =>
                    Problem(HealthCheckResult.Warning, $"No domain controller of {name} answers. Wondarr's own login still works."),
                DomainFailure.ClockSkew =>
                    Problem(HealthCheckResult.Error, $"The clocks of Wondarr and {name} are more than five minutes apart, so nobody can sign in with a domain account."),
                _ => Problem(HealthCheckResult.Error, $"{name} no longer accepts Wondarr's account {domain.Settings.AccountName}. Leave the domain in Settings → General and join it again."),
            };
        }
    }

    private HealthCheck Problem(HealthCheckResult result, string message) => new(Name, result, message, null);
}
