# Lakona.Game.Clustering.Postgres

PostgreSQL Membership storage for multi-process Lakona clusters. Reference this
Adapter from the stable server application.

## Install and Register

```powershell
dotnet add package Lakona.Game.Clustering.Postgres
```

```csharp
services.AddLakonaPostgresClustering(configuration);
```

Schema 2 preserves each node's last committed generation after cleanup.
To upgrade schema 1, stop all nodes, back up Membership storage and run
`database/postgresql/membership.sql` with a deployment account.
Grant the runtime account access to the new generation table. Restart with matching Adapters.

See [Membership providers](https://github.com/bruce48x/Lakona/blob/main/docs/cluster.md#providers) for connection
configuration, the packaged `database/postgresql/membership.sql` deployment
step, runtime grants, and handling of incompatible storage.
