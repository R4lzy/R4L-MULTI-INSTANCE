using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace R4L.MultiInstance.Core.Storage;

/// <summary>
/// Reads and writes accounts.json inside the app's local data folder.
/// Writes go to a temp file first so a crash mid-write cannot leave a half-written file.
/// </summary>
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string DataDirectory { get; }
    public string FilePath { get; }
    public string BackupPath { get; }

    public AccountStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("A data directory is required.", nameof(dataDirectory));
        }

        DataDirectory = Path.GetFullPath(dataDirectory);
        FilePath = Path.Combine(DataDirectory, "accounts.json");
        BackupPath = FilePath + ".bak";
    }

    public AccountFile Load()
    {
        if (!File.Exists(FilePath))
        {
            return new AccountFile();
        }

        string json;
        try
        {
            json = File.ReadAllText(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AccountStoreException($"Could not read {FilePath}: {ex.Message}", ex);
        }

        AccountFile? file;
        try
        {
            file = JsonSerializer.Deserialize<AccountFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new AccountStoreException($"The saved accounts file at {FilePath} is not valid JSON.", ex);
        }

        if (file is null)
        {
            throw new AccountStoreException("The saved accounts file is empty.");
        }

        if (file.Version != AccountFile.CurrentVersion)
        {
            throw new AccountStoreException(
                $"The saved accounts file uses version {file.Version}, but this build only reads version {AccountFile.CurrentVersion}.");
        }

        file.Accounts ??= new List<StoredAccount>();
        foreach (StoredAccount account in file.Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Id) ||
                account.UserId <= 0 ||
                string.IsNullOrWhiteSpace(account.Username) ||
                string.IsNullOrWhiteSpace(account.ProtectedCookie))
            {
                throw new AccountStoreException("The saved accounts file has an account entry with missing fields.");
            }
        }

        return file;
    }

    public void Save(AccountFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        file.Version = AccountFile.CurrentVersion;

        string tempPath = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(DataDirectory);
            string json = JsonSerializer.Serialize(file, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (File.Exists(FilePath))
            {
                try
                {
                    File.Copy(FilePath, BackupPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keeping a backup is best effort; the fresh save below is what matters.
                }
            }

            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new AccountStoreException($"Could not save accounts to {FilePath}: {ex.Message}", ex);
        }
    }
}
