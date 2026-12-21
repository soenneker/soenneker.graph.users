using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Soenneker.Utils.Retry;
using Soenneker.Exceptions.Suite;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Graph.Client.Abstract;
using Soenneker.Graph.Users.Abstract;
using Soenneker.Utils.BackgroundQueue.Abstract;
using Soenneker.Utils.Random;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Graph.Users;

/// <inheritdoc cref="IGraphUsersUtil" />
public sealed class GraphUsersUtil : IGraphUsersUtil
{
    private static readonly LogDefineOptions _debugOptions = new() { SkipEnabledCheck = true };
    private static readonly Action<ILogger, string, Exception?> _logCreating =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Creating user {email} ...", _debugOptions);
    private static readonly Action<ILogger, string?, Exception?> _logUpdating =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Updating user ({id}) ...", _debugOptions);
    private static readonly Action<ILogger, string?, Exception?> _logUpdated =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Successfully updated user ({id})", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logMissing =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: User ({id}) was not found", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logRetrieved =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Retrieved user ({id})", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logRetrieving =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Retrieving user ({id}) ...", _debugOptions);
    private static readonly Action<ILogger, int, Exception?> _logPage =
        LoggerMessage.Define<int>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Retrieved {count} users", _debugOptions);
    private static readonly Action<ILogger, int, Exception?> _logTotal =
        LoggerMessage.Define<int>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Finished retrieving {count} total users", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logEmail =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Retrieving user ({email}) ...", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logDeleted =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "^^ GRAPHUSERUTIL: Deleted user ({id})", _debugOptions);
    private static readonly Action<ILogger, string, Exception?> _logDelete =
        LoggerMessage.Define<string>(LogLevel.Information, default, "^^ GRAPHUSERUTIL: Deleting user ({id}) ...");
    private static readonly Action<ILogger, string, Exception?> _logMissingEmail =
        LoggerMessage.Define<string>(LogLevel.Warning, default, "^^ GRAPHUSERUTIL: Could not find user ({email})");

    private readonly IConfiguration _config;
    private readonly ILogger<GraphUsersUtil> _logger;
    private readonly IBackgroundQueue _backgroundQueue;
    private readonly IGraphClientUtil _graphClientUtil;

    private static readonly string[] _commonSelect =
    [
        "id", "displayName", "createdDateTime",
        "identities",
        "givenName", "surname", "jobTitle",
        "mail",
        "otherMails",
        "userPrincipalName"
    ];

    private static readonly RetryPolicy _retry = new(3, Backoff.Custom(static attempt =>
        TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(RandomUtil.Next(0, 500))))
    {
        ShouldRetry = static ex => ex is not Microsoft.Graph.Models.ODataErrors.ODataError { ResponseStatusCode: 404 }
    };

    public GraphUsersUtil(IConfiguration config, ILogger<GraphUsersUtil> logger, IBackgroundQueue backgroundQueue, IGraphClientUtil graphClientUtil)
    {
        _config = config;
        _logger = logger;
        _backgroundQueue = backgroundQueue;
        _graphClientUtil = graphClientUtil;
    }

    public async ValueTask<User> Create(string firstName, string lastName, string? role, string email, string password, bool forceChangePassword = false,
        CancellationToken cancellationToken = default)
    {
        if (firstName.IsNullOrEmpty())
            throw new ArgumentException("^^ GRAPHUSERUTIL: First name cannot be null or empty", nameof(firstName));

        if (lastName.IsNullOrEmpty())
            throw new ArgumentException("^^ GRAPHUSERUTIL: Last name cannot be null or empty", nameof(lastName));

        if (email.IsNullOrEmpty())
            throw new ArgumentException("^^ GRAPHUSERUTIL: Email cannot be null or empty", nameof(email));

        if (password.IsNullOrEmpty())
            throw new ArgumentException("^^ GRAPHUSERUTIL: Password cannot be null or empty", nameof(password));

        if (_logger.IsEnabled(LogLevel.Debug))
            _logCreating(_logger, email, null);

        var user = new User
        {
            AccountEnabled = true,
            Surname = lastName,
            GivenName = firstName,
            DisplayName = $"{firstName} {lastName}",
            Mail = email,
            PasswordProfile = new PasswordProfile
            {
                ForceChangePasswordNextSignIn = forceChangePassword,
                Password = password
            },
            Identities =
            [
                new ObjectIdentity
                {
                    SignInType = "emailAddress",
                    Issuer = _config.GetStringStrict("Azure:AzureAd:NonCustomDomain"),
                    IssuerAssignedId = email
                }
            ],
            JobTitle = role,
            PasswordPolicies = "DisablePasswordExpiration"
        };

        User? result;

        try
        {
            result = await (await _graphClientUtil.Get(cancellationToken)
                                                  .NoSync()).Users.PostAsync(user, requestConfiguration =>
                                                            {
                                                                requestConfiguration.Headers.Add("ConsistencyLevel", "eventual");
                                                                requestConfiguration.Headers.Add("Prefer", "return=representation");
                                                            }, cancellationToken)
                                                            .NoSync();
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError e)
        {
            string? reason = e.Error?.Message;

            _logger.LogError(e, "^^ GRAPHUSERUTIL: Could not create AAD user: {reason}", reason);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "^^ GRAPHUSERUTIL: Could not create AAD user");
            throw;
        }

        if (result == null)
            throw new InvalidOperationException("^^ GRAPHUSERUTIL: User creation succeeded but returned null user");

        return result;
    }

    public async ValueTask<User?> Update(User user, CancellationToken cancellationToken = default)
    {
        if (user.Id.IsNullOrEmpty())
            throw new ArgumentException("^^ GRAPHUSERUTIL: User ID must be populated to perform update", nameof(user));

        if (_logger.IsEnabled(LogLevel.Debug))
            _logUpdating(_logger, user.Id, null);

        try
        {
            User? updatedUser = await (await _graphClientUtil.Get(cancellationToken)
                                                             .NoSync()).Users[user.Id]
                                                                       .PatchAsync(user, requestConfiguration =>
                                                                       {
                                                                           requestConfiguration.Headers.Add("ConsistencyLevel", "eventual");
                                                                       }, cancellationToken)
                                                                       .NoSync();

            if (_logger.IsEnabled(LogLevel.Debug))
                _logUpdated(_logger, user.Id, null);

            return updatedUser;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError e)
        {
            string? reason = e.Error?.Message;
            _logger.LogError(e, "^^ GRAPHUSERUTIL: Failed to update user ({id}): {reason}", user.Id, reason);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "^^ GRAPHUSERUTIL: Unexpected error updating user ({id})", user.Id);
            throw;
        }
    }

    public async ValueTask<User?> Get(string id, CancellationToken cancellationToken = default)
    {
        User? user;

        try
        {
            user = await _retry.RunAsync(token => InternalGet(id, token), cancellationToken).NoSync();
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError e) when (e.ResponseStatusCode == 404)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logMissing(_logger, id, null);
            return null;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "^^ GRAPHUSERUTIL: Final error. Could not retrieve AAD user: {reason}", e.Message);
            throw;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logRetrieved(_logger, id, null);
        return user;
    }

    private async ValueTask<User?> InternalGet(string id, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logRetrieving(_logger, id, null);

        User? user = await (await _graphClientUtil.Get(cancellationToken)
                                                  .NoSync()).Users[id]
                                                            .GetAsync(requestConfiguration =>
                                                            {
                                                                requestConfiguration.Headers.Add("ConsistencyLevel", "eventual");
                                                                requestConfiguration.QueryParameters.Select = _commonSelect;
                                                            }, cancellationToken)
                                                            .NoSync();

        return user;
    }

    public async ValueTask<List<User>> GetAll(CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("^^ GRAPHUSERUTIL: Retrieving all users...");

        GraphServiceClient graphClient = await _graphClientUtil.Get(cancellationToken)
                                                               .NoSync();

        UserCollectionResponse? firstPage = await graphClient.Users.GetAsync(requestConfiguration =>
                                                             {
                                                                 requestConfiguration.Headers.Add("ConsistencyLevel", "eventual");
                                                                 requestConfiguration.QueryParameters.Select = _commonSelect;
                                                             }, cancellationToken)
                                                             .NoSync();

        if (firstPage?.Value is not { } firstUsers)
            return [];

        if (_logger.IsEnabled(LogLevel.Debug))
            _logPage(_logger, firstUsers.Count, null);

        if (string.IsNullOrEmpty(firstPage.OdataNextLink))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_logger.IsEnabled(LogLevel.Debug))
                _logTotal(_logger, firstUsers.Count, null);

            return new List<User>(firstUsers);
        }

        var users = new List<User>(firstUsers.Count);

        PageIterator<User, UserCollectionResponse>? pageIterator = PageIterator<User, UserCollectionResponse>.CreatePageIterator(graphClient, firstPage, user =>
        {
            users.Add(user);
            return true;
        });

        await pageIterator.IterateAsync(cancellationToken)
                          .NoSync();

        if (_logger.IsEnabled(LogLevel.Debug))
            _logTotal(_logger, users.Count, null);

        return users;
    }

    public async ValueTask<User?> GetFirst(CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("^^ GRAPHUSERUTIL: Retrieving first user...");

        UserCollectionResponse? getUserResponse = await (await _graphClientUtil.Get(cancellationToken)
                                                                               .NoSync()).Users.GetAsync(requestConfiguration =>
                                                                                         {
                                                                                             requestConfiguration.Headers.Add("ConsistencyLevel", "eventual");
                                                                                             requestConfiguration.QueryParameters.Select = _commonSelect;
                                                                                             requestConfiguration.QueryParameters.Top = 1;
                                                                                         }, cancellationToken)
                                                                                         .NoSync();

        if (getUserResponse?.Value is not { Count: > 0 } results)
        {
            _logger.LogWarning("^^ GRAPHUSERUTIL: There are apparently no users in Graph at this time");
            return null;
        }

        _logger.LogDebug("^^ GRAPHUSERUTIL: Retrieved first user");

        return results[0];
    }

    // TODO: Probably a way to grab the user via userPrincipalName instead of filtering on identities
    public async ValueTask<User?> GetByEmail(string email, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logEmail(_logger, email, null);
        string escapedEmail = email.Replace("'", "''", StringComparison.Ordinal);

        UserCollectionResponse? getUserResponse = await (await _graphClientUtil.Get(cancellationToken)
                                                                               .NoSync()).Users.GetAsync(requestConfiguration =>
                                                                                         {
                                                                                             requestConfiguration.QueryParameters.Select = _commonSelect;
                                                                                             requestConfiguration.QueryParameters.Filter =
                                                                                                 $"mail eq '{escapedEmail}' " + $"or userPrincipalName eq '{escapedEmail}' " +
                                                                                                 $"or identities/any(c:c/issuerAssignedId eq '{escapedEmail}')";
                                                                                         }, cancellationToken)
                                                                                         .NoSync();

        if (getUserResponse?.Value is not { Count: > 0 } results)
        {
            _logMissingEmail(_logger, email, null);
            return null;
        }

        _logger.LogDebug("^^ GRAPHUSERUTIL: Retrieved user");

        return results[0];
    }

    public async ValueTask Delete(string id, bool skipValidation = false, CancellationToken cancellationToken = default)
    {
        if (!skipValidation)
        {
            User? user = await Get(id, cancellationToken);

            if (user == null)
                throw new EntityNotFoundException($"User ({id}) does not exist, cannot delete");
        }

        _logDelete(_logger, id, null);

        await _backgroundQueue.QueueTask((util: _graphClientUtil, userId: id, logger: _logger), static async (s, ct) =>
                              {
                                  await (await s.util.Get(ct)
                                                .NoSync()).Users[s.userId]
                                                          .DeleteAsync(null, ct)
                                                          .NoSync();

                                  if (s.logger.IsEnabled(LogLevel.Debug))
                                      _logDeleted(s.logger, s.userId, null);
                              }, cancellationToken)
                              .NoSync();
    }
}
