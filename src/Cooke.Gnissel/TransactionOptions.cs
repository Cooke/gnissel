using System.Data;

namespace Cooke.Gnissel;

/// <summary>
/// How <c>Transaction(...)</c> starts its transaction. An <see cref="System.Data.IsolationLevel"/> converts
/// implicitly, so <c>IsolationLevel.RepeatableRead</c> can be passed where options are expected.
/// </summary>
/// <example>
/// <code>
/// // One consistent, read only snapshot for several queries
/// await db.Transaction(async tx => ..., TransactionOptions.ReadOnlyRepeatableRead);
///
/// // Other combinations
/// await db.Transaction(async tx => ..., new TransactionOptions(IsolationLevel.Serializable) { ReadOnly = true });
/// </code>
/// </example>
public readonly record struct TransactionOptions
{
    // default(TransactionOptions) holds 0, which is no IsolationLevel: it stands for Unspecified
    private readonly IsolationLevel _isolationLevel;

    public TransactionOptions(IsolationLevel isolationLevel = IsolationLevel.Unspecified) =>
        _isolationLevel = isolationLevel == IsolationLevel.Unspecified ? 0 : isolationLevel;

    /// <summary>The isolation level; <see cref="System.Data.IsolationLevel.Unspecified"/> uses the database default.</summary>
    public IsolationLevel IsolationLevel =>
        _isolationLevel == 0 ? IsolationLevel.Unspecified : _isolationLevel;

    /// <summary>
    /// The transaction may not write (SQL <c>READ ONLY</c>): statements that change data fail.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// PostgreSQL <c>DEFERRABLE</c>: a <c>SERIALIZABLE</c>, <c>READ ONLY</c> transaction waits for a snapshot
    /// that cannot conflict, and then runs without the overhead of serializable checks and without being
    /// cancelled by a serialization failure. Adapters that do not support it throw.
    /// </summary>
    public bool Deferrable { get; init; }

    /// <summary>Whether the transaction needs a statement for its access mode after it has begun.</summary>
    public bool HasTransactionMode => ReadOnly || Deferrable;

    /// <summary><c>READ COMMITTED</c>: each statement sees the data committed before it started.</summary>
    public static TransactionOptions ReadCommitted => new(IsolationLevel.ReadCommitted);

    /// <summary><c>REPEATABLE READ</c>: every statement sees the snapshot taken by the first one.</summary>
    public static TransactionOptions RepeatableRead => new(IsolationLevel.RepeatableRead);

    /// <summary>
    /// <c>SERIALIZABLE</c>: as if the transactions ran one at a time. Be ready to retry on a serialization
    /// failure.
    /// </summary>
    public static TransactionOptions Serializable => new(IsolationLevel.Serializable);

    /// <summary><c>READ COMMITTED, READ ONLY</c>.</summary>
    public static TransactionOptions ReadOnlyReadCommitted => ReadCommitted with { ReadOnly = true };

    /// <summary>
    /// <c>REPEATABLE READ, READ ONLY</c>: one consistent snapshot for several reads, for example a report or an
    /// export, while others write. Takes no locks that writers wait for.
    /// </summary>
    public static TransactionOptions ReadOnlyRepeatableRead => RepeatableRead with { ReadOnly = true };

    /// <summary><c>SERIALIZABLE, READ ONLY</c>.</summary>
    public static TransactionOptions ReadOnlySerializable => Serializable with { ReadOnly = true };

    /// <summary>
    /// <c>SERIALIZABLE, READ ONLY, DEFERRABLE</c> (PostgreSQL): may wait briefly at the start, then reads a
    /// snapshot that is consistent with every serializable transaction, without serialization failures. For long
    /// reports and backups.
    /// </summary>
    public static TransactionOptions ReadOnlySerializableDeferrable =>
        ReadOnlySerializable with { Deferrable = true };

    public static implicit operator TransactionOptions(IsolationLevel isolationLevel) => new(isolationLevel);
}
