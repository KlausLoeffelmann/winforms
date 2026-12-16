// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Microsoft.Extensions.WinForms;

/// <summary>
///  Describes an immutable committed snapshot separately from delivery of its change notifications.
/// </summary>
public sealed class UserSettingsCommit
{
    /// <summary>
    ///  Creates a snapshot of a committed settings document.
    /// </summary>
    /// <param name="schemaVersion">The positive schema version of the committed document.</param>
    /// <param name="revision">The positive revision of the commit.</param>
    /// <param name="settings">The committed JSON object. The snapshot does not retain the source document.</param>
    /// <param name="notificationCompletion">
    ///  The task representing change notification delivery, or <see cref="Task.CompletedTask"/> when no delivery is pending.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="schemaVersion"/> or <paramref name="revision"/> is not positive.</exception>
    /// <exception cref="ArgumentException"><paramref name="settings"/> is not a JSON object.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="notificationCompletion"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The source JSON document was disposed.</exception>
    public UserSettingsCommit(int schemaVersion, long revision, JsonElement settings, Task notificationCompletion)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        ArgumentNullException.ThrowIfNull(notificationCompletion);
        if (settings.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(SettingsSR.InvalidModel, nameof(settings));
        }

        SchemaVersion = schemaVersion;
        Revision = revision;
        Settings = settings.Clone();
        NotificationCompletion = notificationCompletion;
    }

    /// <summary>
    ///  Gets the document's schema version.
    /// </summary>
    public int SchemaVersion { get; }

    /// <summary>
    ///  Gets the committed revision, increasing for writes observed by the same service instance.
    /// </summary>
    public long Revision { get; }

    /// <summary>
    ///  Gets the immutable JSON model, without a dependency on a caller-owned JsonDocument.
    /// </summary>
    public JsonElement Settings { get; }

    /// <summary>
    ///  Gets notification completion; subscriber failures fault this task after persistence succeeds.
    /// </summary>
    public Task NotificationCompletion { get; }
}

/// <summary>
///  Supplies an immutable committed user-settings snapshot to a change subscriber.
/// </summary>
public sealed class UserSettingsChangedEventArgs : EventArgs
{
    /// <summary>
    ///  Creates the change notification for a committed settings snapshot.
    /// </summary>
    /// <param name="commit">The committed snapshot.</param>
    /// <exception cref="ArgumentNullException"><paramref name="commit"/> is null.</exception>
    public UserSettingsChangedEventArgs(UserSettingsCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        Commit = commit;
    }

    /// <summary>
    ///  Gets the committed snapshot.
    /// </summary>
    public UserSettingsCommit Commit { get; }
}
