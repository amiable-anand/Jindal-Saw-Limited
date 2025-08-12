using SQLite;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Jindal.Models
{
    /// <summary>
    /// Represents a pending sync operation to be executed when online
    /// </summary>
    public class SyncOperation
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }

        /// <summary>
        /// Unique identifier for idempotency - prevents duplicate operations
        /// </summary>
        [NotNull, Unique]
        public string IdempotencyToken { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Type of operation: CREATE, UPDATE, DELETE
        /// </summary>
        [NotNull]
        public SyncOperationType OperationType { get; set; }

        /// <summary>
        /// Entity type: User, Room, Location, CheckInOut
        /// </summary>
        [NotNull]
        public string EntityType { get; set; } = string.Empty;

        /// <summary>
        /// Entity ID (for updates and deletes)
        /// </summary>
        public int? EntityId { get; set; }

        /// <summary>
        /// JSON serialized payload of the entity data
        /// </summary>
        [NotNull]
        public string PayloadJson { get; set; } = string.Empty;

        /// <summary>
        /// Current status of the sync operation
        /// </summary>
        public SyncOperationStatus Status { get; set; } = SyncOperationStatus.Pending;

        /// <summary>
        /// When the operation was created locally
        /// </summary>
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// When the last sync attempt was made
        /// </summary>
        public DateTime? LastAttemptAt { get; set; }

        /// <summary>
        /// Number of sync attempts made
        /// </summary>
        public int AttemptCount { get; set; } = 0;

        /// <summary>
        /// Maximum retry attempts before giving up
        /// </summary>
        public int MaxRetries { get; set; } = 5;

        /// <summary>
        /// Error message from last failed sync attempt
        /// </summary>
        public string? LastError { get; set; }

        /// <summary>
        /// When the operation was successfully synced
        /// </summary>
        public DateTime? SyncedAt { get; set; }

        /// <summary>
        /// Priority of the operation (higher numbers = higher priority)
        /// </summary>
        public int Priority { get; set; } = 0;

        // Helper methods
        public T? GetPayload<T>() where T : class
        {
            if (string.IsNullOrEmpty(PayloadJson))
                return null;

            try
            {
                return JsonSerializer.Deserialize<T>(PayloadJson);
            }
            catch
            {
                return null;
            }
        }

        public void SetPayload<T>(T payload) where T : class
        {
            PayloadJson = JsonSerializer.Serialize(payload);
        }

        public bool CanRetry()
        {
            return Status == SyncOperationStatus.Failed && AttemptCount < MaxRetries;
        }

        public bool IsExpired(TimeSpan maxAge)
        {
            return DateTime.UtcNow - CreatedAt > maxAge;
        }
    }

    public enum SyncOperationType
    {
        Create = 1,
        Update = 2,
        Delete = 3
    }

    public enum SyncOperationStatus
    {
        Pending = 1,
        InProgress = 2,
        Synced = 3,
        Failed = 4,
        Cancelled = 5
    }

    /// <summary>
    /// Conflict resolution result
    /// </summary>
    public class SyncConflictResolution
    {
        public bool Resolved { get; set; }
        public string Resolution { get; set; } = "ServerWins"; // ServerWins, ClientWins, Merge
        public string? ResolvedPayloadJson { get; set; }
        public string? ConflictReason { get; set; }
    }
}
