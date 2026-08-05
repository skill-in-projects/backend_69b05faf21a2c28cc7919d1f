using Backend.Controllers;
using Xunit;

namespace Backend.Tests;

// Checks that the integrity check actually catches a modified snapshot. This is the thing the
// customer asked for - proving to an auditor that a saved report was not changed afterwards - so
// it felt like the one part worth a test.
public class ReportSnapshotTests
{
    [Fact]
    public void AlteredSnapshotData_FailsTheIntegrityCheck()
    {
        // A snapshot is saved: this is the exact string that goes into data_json.
        var storedDataJson = "[{\"day\":\"2026-04-10\",\"contributions\":3,\"total\":1500}]";
        var storedChecksum = ReportsController.ComputeChecksum(storedDataJson);

        // Someone edits the stored row afterwards - one number changed, 1500 -> 1400.
        var alteredDataJson = "[{\"day\":\"2026-04-10\",\"contributions\":3,\"total\":1400}]";
        var checksumAfterEdit = ReportsController.ComputeChecksum(alteredDataJson);

        // That is what GET /api/reports/snapshots/{id} compares, so verified would come back false.
        var verified = string.Equals(checksumAfterEdit, storedChecksum, StringComparison.OrdinalIgnoreCase);

        Assert.False(verified);
    }

    [Fact]
    public void UntouchedSnapshotData_PassesTheIntegrityCheck()
    {
        var storedDataJson = "[{\"day\":\"2026-04-10\",\"contributions\":3,\"total\":1500}]";
        var storedChecksum = ReportsController.ComputeChecksum(storedDataJson);

        var checksumOnRead = ReportsController.ComputeChecksum(storedDataJson);
        var verified = string.Equals(checksumOnRead, storedChecksum, StringComparison.OrdinalIgnoreCase);

        Assert.True(verified);
    }
}
