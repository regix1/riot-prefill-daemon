#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

/// <summary>
/// The size the panel shows for each selected game. A game whose size cannot be read must say so, and must not take
/// the sizes of the other games with it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class GameSizeReadTests
{
    [Test]
    public async Task AGameWhoseSizeCannotBeReadSaysSoBesideOneThatIsSized()
    {
        string directory = Directory.CreateTempSubdirectory("riot-size-").FullName;
        using var handler = new PrefillRunTests.FailingReleaseLookup(new ConcurrentPrefillTests.LocalRequests(), "valorant") { Fail = true };
        try
        {
            using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(directory, handler);
            // A saved selection can name a product this daemon does not know, which SetSelectedApps would leave out.
            await File.WriteAllTextAsync(Path.Combine(directory, "selectedAppsToPrefill.json"), """["valorant","bacon","zzz"]""");

            string rows;
            try
            {
                SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([], ["en"], CancellationToken.None)
                    .WaitAsync(TeamfightTacticsTests.Bound);
                // Read from the reply the manager gets, which decides from unavailableReasonCode.
                using JsonDocument reply = JsonDocument.Parse(
                    JsonSerializer.Serialize(status, DaemonSerializationContext.Default.SelectedAppsStatus));
                IEnumerable<string> apps = reply.RootElement.GetProperty("apps").EnumerateArray().Select(app =>
                    app.GetProperty("appId").GetString()
                    + (app.GetProperty("downloadSize").GetInt64() > 0 ? " sized " : " 0 ")
                    + (app.TryGetProperty("unavailableReasonCode", out JsonElement code) ? code.GetString() : "no reason"));
                rows = string.Join("; ", apps);
            }
            catch (System.Net.Http.HttpRequestException refused)
            {
                rows = "no size for any game: " + refused.Message;
            }

            Assert.That(rows, Is.EqualTo("valorant 0 size-failed; bacon sized no reason; zzz 0 size-failed"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
