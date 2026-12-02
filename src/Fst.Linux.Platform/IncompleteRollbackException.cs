using Fst.Core;

namespace Fst.App;

// Files may still contain partially committed changes. Callers must stop
// deployment and keep Steam closed until the backup has been inspected.
public sealed class IncompleteRollbackException(string backupDirectory, Exception innerException)
    : IncompleteBatchRollbackException(L.F("Rollback was incomplete. Backup and diagnostics: {0}", backupDirectory), backupDirectory, innerException);
