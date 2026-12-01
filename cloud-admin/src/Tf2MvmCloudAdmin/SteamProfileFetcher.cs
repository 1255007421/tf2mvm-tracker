using System.Xml;
using System.Xml.Linq;

namespace Tf2MvmCloudAdmin;

public interface ISteamProfileFetcher
{
    Task<string?> FetchNicknameAsync(long steamId, CancellationToken cancellationToken);
}

internal sealed class SteamProfileFetcher(HttpClient client) : ISteamProfileFetcher
{
    internal const int MaxProfileBytes = 64 * 1024;

    public async Task<string?> FetchNicknameAsync(long steamId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(
                $"https://steamcommunity.com/profiles/{Input.SteamId(steamId)}/?xml=1", cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = XmlReader.Create(body, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxProfileBytes
            });
            return XDocument.Load(reader).Root?.Element("steamID")?.Value;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
