# Lakona.Game.Clustering.Redis

Redis Membership storage for multi-process Lakona clusters. Reference this
Adapter from the stable server application.

## Install and Register

```powershell
dotnet add package Lakona.Game.Clustering.Redis
```

```csharp
services.AddLakonaRedisClustering(configuration);
```

Schema 2 preserves each node's last committed generation after cleanup.
To upgrade schema 1, stop all nodes, back up Membership storage and run
`database/redis/upgrade-membership-v1.lua` on the existing key.
New Redis keys initialize automatically. Restart with matching Adapters.

See [Membership providers](https://github.com/bruce48x/Lakona/blob/main/docs/cluster.md#providers) for connection and key
configuration, atomic updates, persistence, eviction policy, and production
deployment requirements.
