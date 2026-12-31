# Lakona.Game.Clustering.MySql

MySQL Membership storage for multi-process Lakona clusters. Reference this
Adapter from the stable server application.

## Install and Register

```powershell
dotnet add package Lakona.Game.Clustering.MySql
```

```csharp
services.AddLakonaMySqlClustering(configuration);
```

Schema 2 preserves each node's last committed generation after cleanup.
To upgrade schema 1, stop all nodes, back up Membership storage and run
`database/mysql/membership.sql` with a deployment account.
Grant the runtime account access to the new generation table. Restart with matching Adapters.

See [Membership providers](https://github.com/bruce48x/Lakona/blob/main/docs/cluster.md#providers) for supported MySQL
storage, connection configuration, the packaged `database/mysql/membership.sql`
deployment step, runtime grants, and handling of incompatible storage.
