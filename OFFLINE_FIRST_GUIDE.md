# 🔄 Jindal Guest Management - Offline-First Architecture Guide

## 📋 Overview

This guide covers the complete offline-first implementation for the Jindal Guest Management System. The system now provides seamless operation whether online or offline, with automatic synchronization when connectivity is restored.

## 🏗️ Architecture Overview

### Core Components

1. **HybridDataService** - Main data interface that automatically switches between online/offline
2. **LocalSqliteDataStore** - SQLite-based offline storage with sync operation tracking
3. **ApiDataStore** - HTTP API client with retry policies and conflict resolution
4. **BackgroundSyncManager** - Automatic sync with exponential backoff and conflict handling

### Technology Stack

- **.NET MAUI 9.0** - Cross-platform UI framework
- **SQLite** - Local database with sync operation queue
- **ASP.NET Core 9.0** - REST API backend
- **Polly 8.4** - Retry policies and circuit breaker
- **Entity Framework Core 9.0** - ORM for SQL Server
- **System.Text.Json** - JSON serialization for sync payloads

## 🚀 Quick Start

### Prerequisites

- .NET 9.0 SDK
- SQL Server (existing database - no changes required)
- Visual Studio 2022 with .NET MAUI workload

### Running the Application

1. **Start the API**:
   ```bash
   cd JindalGuestHouseAPI
   dotnet run
   ```

2. **Run the Client**:
   ```bash
   dotnet run --framework net9.0-windows10.0.19041.0
   ```

### Environment Configuration

The application uses `appsettings.json` for configuration:

```json
{
  "ApiSettings": {
    "BaseUrl": "http://localhost:5177/api/",
    "TimeoutSeconds": 30,
    "RetryCount": 3
  },
  "SyncSettings": {
    "EnableAutoSync": true,
    "SyncIntervalMinutes": 5,
    "MaxRetryAttempts": 5,
    "ConflictResolutionStrategy": "ServerWins"
  }
}
```

## 📱 Offline-First Behavior

### Automatic Mode Detection

The system automatically determines the best operational mode:

- **Online Mode**: When API is available and reachable
- **Offline Mode**: When network is unavailable or API is down
- **Offline (Preferred)**: When explicitly set for testing/development

### Data Flow

```
User Operation → HybridDataService → [Online: API | Offline: SQLite + Sync Queue]
                                                        ↓
                                          BackgroundSyncManager (when online)
                                                        ↓
                                                  SQL Server API
```

### Sync Operation Types

1. **CREATE**: New entities created offline
2. **UPDATE**: Modified entities with conflict detection
3. **DELETE**: Entities marked for deletion

Each operation includes:
- Unique idempotency token
- Priority level (Location > Room > User > CheckInOut)
- Retry count and backoff timing
- Conflict resolution metadata

## 🔧 Implementation Details

### SQLite Schema Extensions

The offline implementation adds a `SyncOperation` table:

```sql
CREATE TABLE SyncOperation (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    IdempotencyToken TEXT UNIQUE NOT NULL,
    OperationType INTEGER NOT NULL,
    EntityType TEXT NOT NULL,
    EntityId INTEGER,
    PayloadJson TEXT NOT NULL,
    Status INTEGER NOT NULL DEFAULT 1,
    CreatedAt DATETIME NOT NULL,
    AttemptCount INTEGER NOT NULL DEFAULT 0,
    MaxRetries INTEGER NOT NULL DEFAULT 5,
    LastError TEXT
);
```

### Conflict Resolution

The system implements a **Server Wins** strategy by default:

1. When syncing updates, check if server version exists
2. If server version is newer, server data takes precedence
3. Local changes are logged but not applied
4. Configurable per-entity resolution strategies available

### Idempotency Handling

Each sync operation has a unique token to prevent duplicate processing:
- Generated on operation creation
- Sent with API requests
- Server can safely ignore duplicate operations
- Failed operations retain their token for retry

## 🧪 Testing

### Running Tests

```bash
# Run all offline-first tests
dotnet test Tests/OfflineFirstTests.cs

# Run performance tests
dotnet test Tests/OfflineFirstTests.cs --filter "PerformanceTests"
```

### Test Scenarios Covered

1. **Basic Offline Storage**
   - Create, read, update, delete operations
   - Data persistence across app restarts
   - Available rooms calculation logic

2. **Sync Operation Tracking**
   - Operations queued when offline
   - Idempotency token generation
   - Priority-based sync ordering

3. **Hybrid Service Behavior**
   - Online/offline mode switching
   - Fallback to local when API unavailable
   - Data consistency across modes

4. **Sync Manager Functions**
   - Background sync scheduling
   - Exponential backoff retry logic
   - Conflict detection and resolution
   - Old operation cleanup

5. **Integration Scenarios**
   - Offline-to-online workflow
   - Large-scale sync operations
   - Error handling and recovery

### Testing Offline Scenarios

#### Scenario 1: Create Data While Offline

```csharp
// Force offline mode
hybridService.SetPreferOfflineMode(true);

// Create entities - they'll be queued for sync
await hybridService.CreateUserAsync(new User { ... });
await hybridService.CreateRoomAsync(new Room { ... });

// Check pending operations
var pendingCount = await syncManager.GetPendingOperationsCountAsync();
Assert.True(pendingCount > 0);

// Go back online
hybridService.SetPreferOfflineMode(false);

// Trigger sync
await syncManager.SyncNowAsync();
```

#### Scenario 2: API Unavailable Fallback

```csharp
// With API down, operations should still work via local store
var users = await hybridService.GetUsersAsync(); // Returns local data
var success = await hybridService.CreateUserAsync(user); // Queued for sync
```

### Performance Benchmarks

- **Bulk Insert**: 100 entities < 5 seconds
- **Large Query**: 200+ entities < 1 second
- **Sync Processing**: 50 operations < 10 seconds

## 🔍 Monitoring and Diagnostics

### Sync Status Monitoring

```csharp
var status = await syncManager.GetSyncStatusAsync();

// Check key metrics
Console.WriteLine($"Online: {status.IsOnline}");
Console.WriteLine($"Pending Operations: {status.PendingOperations}");
Console.WriteLine($"Last Sync: {status.LastSuccessfulSync}");
Console.WriteLine($"Failed Operations: {status.FailedOperations}");
```

### Database Statistics

```csharp
var stats = await hybridService.GetStoreStatisticsAsync();

// View storage info
var localStats = stats["LocalDatabase"];
var connectivity = stats["Connectivity"];
```

### Logging Configuration

The system provides comprehensive logging:

```json
{
  "Logging": {
    "LogLevel": {
      "Jindal.Services.BackgroundSyncManager": "Debug",
      "Jindal.Services.LocalSqliteDataStore": "Debug",
      "Jindal.Services.ApiDataStore": "Debug"
    }
  }
}
```

Log levels:
- **Debug**: Detailed operation tracing
- **Information**: Sync start/completion events
- **Warning**: Retry attempts and conflicts
- **Error**: Sync failures and exceptions

## 🛠️ Configuration

### Sync Settings

```json
{
  "SyncSettings": {
    "EnableAutoSync": true,
    "SyncIntervalMinutes": 5,
    "MaxRetryAttempts": 5,
    "RetryBackoffSeconds": 2,
    "ConflictResolutionStrategy": "ServerWins",
    "CleanupOldSyncOperationsAfterDays": 7
  }
}
```

### Runtime Configuration

```csharp
// Adjust sync interval
await syncManager.SetSyncIntervalAsync(TimeSpan.FromMinutes(10));

// Enable/disable auto-sync
await syncManager.EnableAutoSyncAsync(true);

// Force offline mode for testing
hybridService.SetPreferOfflineMode(true);
```

## 🔧 Troubleshooting

### Common Issues

#### 1. Sync Operations Not Processing

**Symptoms**: Pending count remains high, operations stuck in failed state

**Solutions**:
```csharp
// Check sync status
var status = await syncManager.GetSyncStatusAsync();

// Retry failed operations
await syncManager.RetryFailedOperationsAsync();

// Force manual sync
await syncManager.SyncNowAsync();
```

#### 2. Database Conflicts

**Symptoms**: Conflict events fired, operations failing with "Entity deleted on server"

**Solutions**:
- Review conflict resolution strategy
- Check entity existence before sync
- Implement custom conflict resolution logic

#### 3. Performance Issues

**Symptoms**: Slow sync, large pending queues

**Solutions**:
```csharp
// Clear old synced operations
await syncManager.ClearOldSyncedOperationsAsync(TimeSpan.FromDays(1));

// Adjust sync interval
await syncManager.SetSyncIntervalAsync(TimeSpan.FromMinutes(2));
```

### Debug Commands

```csharp
// Get detailed sync statistics
var stats = await localStore.GetEntityCountsAsync();
foreach (var stat in stats)
{
    Console.WriteLine($"{stat.Key}: {stat.Value}");
}

// View failed operations
var failedOps = await syncManager.GetFailedOperationsAsync();
foreach (var op in failedOps)
{
    Console.WriteLine($"Failed: {op.EntityType} {op.OperationType} - {op.LastError}");
}

// Check database size
var size = await localStore.GetDatabaseSizeAsync();
Console.WriteLine($"Database size: {size / 1024} KB");
```

## 🚦 Best Practices

### 1. Entity Design

- Keep sync payloads minimal
- Use appropriate data types for SQLite
- Implement proper validation before sync

### 2. Error Handling

- Always check operation results
- Implement retry logic for transient failures
- Log errors with sufficient context

### 3. Performance Optimization

- Use appropriate sync intervals based on usage patterns
- Clean up old sync operations regularly
- Monitor database size and performance

### 4. Testing

- Test both online and offline scenarios
- Verify conflict resolution behavior
- Performance test with realistic data volumes

## 📊 Metrics and KPIs

### Key Performance Indicators

1. **Sync Success Rate**: Percentage of operations successfully synced
2. **Average Sync Duration**: Time to process pending operations
3. **Offline Operation Count**: Number of operations created while offline
4. **Conflict Resolution Rate**: Percentage of conflicts automatically resolved
5. **Database Growth Rate**: SQLite database size over time

### Monitoring Queries

```csharp
// Calculate success rate
var allOps = await localStore.GetPendingSyncOperationsAsync();
var successRate = allOps.Count(op => op.Status == SyncOperationStatus.Synced) / (double)allOps.Count * 100;

// Average retry count
var avgRetries = allOps.Where(op => op.Status == SyncOperationStatus.Synced)
                      .Average(op => op.AttemptCount);
```

## 🔮 Future Enhancements

### Planned Features

1. **Batch Sync API**: Process multiple operations in single request
2. **Incremental Sync**: Only sync changed data since last successful sync
3. **Conflict Resolution UI**: Allow users to choose resolution strategy
4. **Sync Scheduling**: Configure different sync intervals per entity type
5. **Offline Alerts**: Notify users when offline for extended periods

### Advanced Configurations

```json
{
  "SyncSettings": {
    "EntitySpecificSettings": {
      "CheckInOut": {
        "SyncIntervalMinutes": 2,
        "Priority": 10
      },
      "User": {
        "SyncIntervalMinutes": 30,
        "Priority": 5
      }
    }
  }
}
```

## 🤝 Contributing

When contributing to the offline-first features:

1. **Add Tests**: All new sync functionality must include tests
2. **Document Changes**: Update this guide for any behavioral changes
3. **Performance Impact**: Consider impact on sync performance
4. **Backward Compatibility**: Maintain compatibility with existing data

### Code Standards

- Use async/await consistently
- Implement proper disposal patterns
- Add comprehensive error handling
- Follow existing logging patterns

---

## 📞 Support

For issues related to offline-first functionality:

1. Check the troubleshooting section above
2. Review log files for detailed error information
3. Test with simplified scenarios to isolate issues
4. Provide sync status and entity counts when reporting issues

**Built with ❤️ for reliable offline-first guest management**
