using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>
/// Sweeps the sources for the rules that keep the API token and the AbuseIPDB key in the operating system's store.
/// The only cipher is config.db's sealing in ConfigSeal.cs, under a random key the operating system's store keeps.
/// </summary>
public sealed class SecretHandlingTests
{
    // A cipher or key derivation here would mean a key or passphrase in the app, which anyone with the binary can read.
    // config.db's AES-GCM sealing is fenced to its file by SealingOnly, and every name below stays banned there too.
    private static readonly string[] OwnCryptography =
    [
        "Aes.Create", "AesCcm", "AesCng", "AesManaged", "AesCryptoServiceProvider", "Rijndael",
        "ChaCha20Poly1305", "TripleDES", "DESCryptoServiceProvider", "DES.Create", "RC2", "SymmetricAlgorithm",
        "EncryptCbc", "DecryptCbc", "EncryptEcb", "DecryptEcb", "RSA.Create", "RSACryptoServiceProvider", "HKDF",
        "Rfc2898DeriveBytes", "PasswordDeriveBytes", "Pbkdf2", "CreateEncryptor", "CreateDecryptor", "ICryptoTransform",
        "CryptoStream", "DataProtectionProvider", "IDataProtector",
    ];

    // The sealing names and the one file that may use each. CryptographicOperations (ZeroMemory) is not swept.
    private static readonly (string Name, string OnlyFile)[] SealingOnly =
    [
        ("AesGcm", "ConfigSeal.cs"),
        ("RandomNumberGenerator", "ConfigSeal.cs"),
    ];

    // Calls that turn bytes into text, which no trace or exception in the config key's files may hold
    private static readonly string[] BytesToText = ["Convert.To", "BitConverter", "Encoding.", "GetString", "Join("];

    // What makes a store that holds the developer's own token
    private static readonly string[] RealStores =
    [
        "IpInfoService.ForCurrentUser(", "SecretStores.ForCurrentUser(", "SecretStores.AbuseIpDbKeyForCurrentUser(",
        "SecretStores.ConfigKeyForCurrentUser(", "new KeychainSecretStore(", "new DpapiSecretStore(",
        "AbuseIpDbService.ForCurrentUser(", "SecretStores.BlobUploadLinkForCurrentUser(",
        "BlobPublisher.ForCurrentUser(",
    ];

    [Fact]
    public void No_source_file_encrypts_or_derives_a_key_itself()
    {
        var offenders = SourceFiles("src")
            .SelectMany(file => OwnCryptography
                .Where(name => File.ReadAllText(file).Contains(name, StringComparison.Ordinal))
                .Select(name => $"{Path.GetFileName(file)}: {name}"))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Sealing_names_are_used_in_one_file()
    {
        foreach ((string name, string onlyFile) in SealingOnly)
        {
            var users = SourceFiles("src")
                .Where(file => File.ReadAllText(file).Contains(name, StringComparison.Ordinal))
                .Select(Path.GetFileName)
                .ToList();

            Assert.Equal([onlyFile], users);
        }
    }

    [Fact]
    public void Config_paths_are_named_only_where_they_belong()
    {
        // On macOS a System.IO open of config.db while SQLite holds it drops SQLite's locks for the whole process. On
        // Windows the key's file is all that tells the secrets apart, so only its store factory may name it.
        List<string> Naming(string pattern) => SourceFiles("src")
            .Where(file => Regex.IsMatch(File.ReadAllText(file), pattern))
            .Select(file => Path.GetFileName(file))
            .Order(StringComparer.Ordinal)
            .ToList();

        string root = RepositoryRoot();
        List<string> Users(string pattern) => SourceFiles("src")
            .Where(file => Regex.IsMatch(File.ReadAllText(file), pattern))
            .Select(file => Path.GetRelativePath(Path.Combine(root, "src", "PoorMansFeed.Core"), file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();

        // Only the store and AppPaths name a path to the file. The bare file names may also appear in the UI's texts,
        // which name the file to the user and open nothing.
        Assert.Equal(["AppPaths.cs", "Config/ConfigStore.cs"],
                     Users(@"\bConfigPath\b|\bUnreadableConfigPath\b|\bConfigMadePath\b|\bConfigMadeFileName\b"));
        static bool IsAppTextFile(string file) =>
            Regex.IsMatch(file, @"^\.\./PoorMansFeed/AppText[^/]*\.cs$", RegexOptions.CultureInvariant);
        List<string> fileNameUsers = Users(@"\bConfigFileName\b|\bUnreadableConfigFileName\b");
        Assert.Contains("AppPaths.cs", fileNameUsers);
        Assert.Contains(fileNameUsers, IsAppTextFile);
        Assert.All(fileNameUsers, file => Assert.True(file == "AppPaths.cs" || IsAppTextFile(file), file));

        string[] appTextFiles = Directory.GetFiles(Path.Combine(root, "src", "PoorMansFeed"), "AppText*.cs");
        Assert.NotEmpty(appTextFiles);
        Assert.All(appTextFiles, file => Assert.DoesNotMatch(AppTextFileAccess, File.ReadAllText(file)));

        Assert.Equal(["AppPaths.cs", "SecretStores.cs"], Naming(@"\bConfigKeyPath\b"));
        Assert.Equal(["AppPaths.cs", "SecretStores.cs"], Naming(@"\bBlobUploadLinkPath\b"));
    }

    // Type names are refused anywhere, so a target-typed new(...) is caught too, and so is any using alias, which
    // could rename File or Directory
    private const string AppTextFileAccess =
        @"\b(File|Directory)\s*\.|\b(FileStream|FileInfo|DirectoryInfo|StreamReader|StreamWriter|SqliteConnection" +
        @"|Process|ProcessStartInfo|FileSystemWatcher)\b" +
        @"|\bPath\.(Combine|Join)\b|\busing\s+static\b|\busing\s+\w+\s*=";

    [Theory]
    [InlineData("File.Open(path)")]
    [InlineData("Directory.Exists(path)")]
    [InlineData("Process.Start(path)")]
    [InlineData("new FileStream(path, FileMode.Open)")]
    [InlineData("new FileInfo(path)")]
    [InlineData("new DirectoryInfo(path)")]
    [InlineData("new StreamReader(path)")]
    [InlineData("new  StreamWriter(path)")]
    [InlineData("new SqliteConnection(text)")]
    [InlineData("FileStream s = new(path, FileMode.Open);")]
    [InlineData("StreamReader r = new(p);")]
    [InlineData("Process p = new() { StartInfo = { FileName = path } };")]
    [InlineData("ProcessStartInfo i = new(path);")]
    [InlineData("new FileSystemWatcher(path)")]
    [InlineData("System.IO.File.ReadAllText(path)")]
    [InlineData("Path.Combine(a, b)")]
    [InlineData("Path.Join(a, b)")]
    [InlineData("using static System.IO.File;")]
    [InlineData("using F = System.IO.File;")]
    [InlineData("File\n    .ReadAllText(path)")]
    public void The_AppText_guard_catches_each_file_access(string probe) => Assert.Matches(AppTextFileAccess, probe);

    [Fact]
    public void The_config_key_is_never_traced()
    {
        // Nothing may turn bytes into text inside a trace or an exception: the key, a read-back or a blob would follow
        IEnumerable<string> Offenders(string name, string text) =>
            new[] { "Trace.", "throw " }
                .SelectMany(opening => Statements(text, opening))
                .Where(statement => BytesToText.Any(call => statement.Text.Contains(call, StringComparison.Ordinal)))
                .Select(statement => $"{name}:{statement.Line}")
                .Distinct();

        // The sweep itself sees a banned call on a later line of a statement, and not one in the statement after it
        Assert.Equal(new[] { "Sample.cs:2" }, Offenders("Sample.cs",
            "int a = 1;\nTrace.TraceWarning($\"x {\n    Convert.ToHexString(key)}\");\nint b = 2;").ToArray());
        Assert.Equal(new[] { "Sample.cs:1" }, Offenders("Sample.cs",
            "throw new ArgumentException(\"a;b\" +\n    BitConverter.ToString(key));").ToArray());
        Assert.Empty(Offenders("Sample.cs", "Trace.TraceWarning(\"a;b\");\nUse(Convert.ToBase64String(key));"));

        string folder = Path.Combine(RepositoryRoot(), "src", "PoorMansFeed.Core", "Config");
        string[] files = [Path.Combine(folder, "ConfigSeal.cs"), Path.Combine(folder, "ConfigKeyStore.cs"),
                          Path.Combine(folder, "ConfigStore.cs")];
        Assert.All(files, file => Assert.True(File.Exists(file), file));

        var offenders = files.SelectMany(file => Offenders(Path.GetFileName(file), File.ReadAllText(file))).ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void ConfigSeal_has_no_fixed_nonce()
    {
        // A nonce must come from RandomNumberGenerator.Fill on every seal, never from a field or the stack
        string text = File.ReadAllText(SourceFiles("src").Single(file => Path.GetFileName(file) == "ConfigSeal.cs"));

        Assert.DoesNotContain("static readonly byte[]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("stackalloc", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ProtectedData.", "DpapiSecretStore.cs")]
    [InlineData("Microsoft.Identity.Client", "KeychainSecretStore.cs")]
    [InlineData("SecretStores.ForCurrentUser(", "IpInfoService.cs")]
    [InlineData("SecretStores.ConfigKeyForCurrentUser(", "IpInfoService.cs")]
    [InlineData("SecretStores.AbuseIpDbKeyForCurrentUser(", "AbuseIpDbService.cs")]
    [InlineData("new AbuseIpDbService(", "AbuseIpDbService.cs")]
    [InlineData("new ConfigSeal(", "ConfigStore.cs")]
    [InlineData("SecretStores.BlobUploadLinkForCurrentUser(", "BlobPublisher.cs")]
    [InlineData("new BlobPublisher(", "BlobPublisher.cs")]
    [InlineData("BlobPublisher.ForCurrentUser(", "App.axaml.cs")]
    public void Each_store_library_is_used_in_one_file(string usage, string onlyFile)
    {
        var users = SourceFiles("src")
            .Where(file => File.ReadAllText(file).Contains(usage, StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Equal([onlyFile], users);
    }

    [Fact]
    public void The_AbuseIPDB_service_makes_its_own_client_that_follows_no_redirect()
    {
        // .NET forwards a custom header such as Key when it follows a redirect to another host, so the key's client is
        // made in one place, over the handler with redirects off
        string text = File.ReadAllText(SourceFiles("src").Single(file => Path.GetFileName(file) == "AbuseIpDbService.cs"));

        Assert.Single(text.Split("new HttpClient(").Skip(1));
        Assert.Contains("new HttpClient(CreateHandler())", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Key_header_is_set_in_one_place()
    {
        var places = SourceFiles("src")
            .SelectMany(file => Enumerable.Repeat(Path.GetFileName(file),
                File.ReadAllText(file).Split("TryAddWithoutValidation(\"Key\"").Length - 1))
            .ToList();

        Assert.Equal(["AbuseIpDbClient.cs"], places);
    }

    [Fact]
    public void The_browser_is_asked_for_a_page_in_one_place()
    {
        // Only a WebPage reaches the browser, through the one https-checked call: Windows hands the launcher's text to
        // ShellExecute. So the call is made once, and no other way to start a program or open a link is used
        string root = RepositoryRoot();
        var calls = SourceFiles("src")
            .SelectMany(file => Enumerable.Repeat(
                Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'),
                Regex.Count(File.ReadAllText(file), Regex.Escape("LaunchUriAsync"))))
            .ToList();

        Assert.Equal(["src/PoorMansFeed/AvaloniaUiServices.cs"], calls);

        // StartInfo also catches a ProcessStartInfo, and a Process started without a Process.Start call
        string[] otherLaunchers = ["Process.Start", "StartInfo", "UseShellExecute", "NavigateUri"];
        string separator = Path.DirectorySeparatorChar.ToString();
        var offenders = SourceFiles("src")
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "src"), "*.axaml", SearchOption.AllDirectories)
                .Where(file => !file.Contains(separator + "obj" + separator, StringComparison.Ordinal)
                    && !file.Contains(separator + "bin" + separator, StringComparison.Ordinal)))
            .Where(file => otherLaunchers.Any(name => File.ReadAllText(file).Contains(name, StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void No_AbuseIPDB_trace_names_a_request_url()
    {
        // The check URL carries the address, and a traced URL is one step from a traced header
        string[] urls = ["RequestUri", "AbuseIpDbCheckUrl", "AbuseIpDbBlacklistUrl"];
        string folder = Path.Combine("src", "PoorMansFeed.Core", "AbuseIpDb");

        IEnumerable<string> Offenders(string name, string text) =>
            Statements(text, "Trace.")
                .Where(statement => urls.Any(url => statement.Text.Contains(url, StringComparison.Ordinal)))
                .Select(statement => $"{name}:{statement.Line}");

        // The sweep itself sees a URL on the second line of a call, and not one in the statement after it
        Assert.Equal(new[] { "Sample.cs:2" }, Offenders("Sample.cs",
            "int a = 1;\nTrace.TraceWarning(string.Create(CultureInfo.InvariantCulture,\n    $\"x; {request.RequestUri}\"));\nint b = 2;").ToArray());
        Assert.Empty(Offenders("Sample.cs", "Trace.TraceWarning(\"a;b\");\nUse(request.RequestUri);"));

        var offenders = SourceFiles(folder)
            .SelectMany(file => Offenders(Path.GetFileName(file), File.ReadAllText(file)))
            .ToList();

        Assert.NotEmpty(SourceFiles(folder));
        Assert.Empty(offenders);
    }

    // BlobClient's one trace of an error code, after it has checked the code's form
    private const string GuardedCodeTrace =
        "Trace.TraceWarning($\"The Blob Storage upload failed with HTTP {status} ({code}).\")";

    [Fact]
    public void No_Blob_Storage_trace_or_throw_names_a_link()
    {
        // A link's query is its SAS and almost any local may hold part of it, so a statement may name only these;
        // literals are fixed text (only their holes are read), and nameof(...) and ex.GetType().Name name no value
        string[] allowed = ["Trace", "TraceWarning", "TraceError", "TraceInformation", "throw", "new", "status", "int"];
        string core = Path.Combine("src", "PoorMansFeed.Core");

        // An error code is traced only where BlobClient checks it is a letter then letters or digits, so only that
        // one statement, as written, may name it
        bool NamesALink(string file, string statement)
        {
            string code = Regex.Replace(statement, "\"(?:[^\"\\\\\r\n]|\\\\.)*\"", literal =>
                string.Join(' ', Regex.Matches(literal.Value, "\\{[^{}]*\\}").Select(hole => hole.Value)));
            code = Regex.Replace(code, "nameof\\([^()]*\\)", "");
            code = Regex.Replace(code, "(?<![A-Za-z0-9_.])ex\\.GetType\\(\\)\\.Name(?![A-Za-z0-9_])", "");
            return Regex.Matches(code, "[A-Za-z_][A-Za-z0-9_]*")
                .Select(token => token.Value)
                .Any(token => !allowed.Contains(token, StringComparer.Ordinal)
                              && !(token == "code" && file == "BlobClient.cs"
                                   && statement.TrimEnd(';') == GuardedCodeTrace)
                              && !(char.IsAsciiLetterUpper(token[0]) && token.EndsWith("Exception", StringComparison.Ordinal)));
        }

        IEnumerable<string> Offenders(string name, string text) =>
            Statements(text, "Trace.").Concat(Statements(text, "throw "))
                .OrderBy(statement => statement.Line)
                .Where(statement => NamesALink(name, statement.Text))
                .Select(statement => $"{name}:{statement.Line}");

        // Flagged samples are read as BlobClient.cs's, the file that allows the most
        Assert.All(new[]
        {
            "throw new FormatException(query);",
            "Trace.TraceWarning(\"The upload failed: \" + uri);",
            "Trace.TraceWarning($\"The upload of {url} failed.\");",
            "Trace.TraceWarning(\"Refused: \" + text);",
            "throw new IOException(ex.Message);",
            "Trace.TraceWarning(\"bad \" + parameters[0]);",
            "throw new IOException(link.SasQuery);",
            "Trace.TraceWarning($\"Bad host {rest}\");",
            "Trace.TraceWarning($\"bad {value}\");",
            "throw new FormatException(found[0].WrittenValue);",
            "Trace.TraceWarning($\"HTTP {(int)response.StatusCode}\");",
            "Trace.TraceWarning($\"x {ex}\");",
            "Trace.TraceWarning($\"x {ex.InnerException}\");",
            "Trace.TraceWarning(\"x\" + ex);",
            "Trace.TraceWarning($\"x {Name}\");",
            "Trace.TraceWarning($\"x {ex.GetType().FullName}\");",
            "Trace.TraceWarning($\"x {innerException}\");",
            "Trace.TraceWarning($\"x {response.GetType().Name}\");",
            "Trace.TraceWarning($\"The Blob Storage upload was refused ({code}).\");",
        }, sample => Assert.True(NamesALink("BlobClient.cs", sample), sample));
        Assert.True(NamesALink("BlobLinks.cs", "Trace.TraceWarning($\"The upload was refused ({code}).\");"));
        Assert.All(new[]
        {
            ("BlobClient.cs", "Trace.TraceWarning($\"The Blob Storage upload failed with HTTP {status}.\");"),
            ("BlobClient.cs", GuardedCodeTrace + ";"),
            ("BlobLinks.cs", "Trace.TraceWarning($\"The Blob Storage upload failed with HTTP {status}.\");"),
            ("BlobLinks.cs", "Trace.TraceWarning(\"The upload link could not be read.\");"),
            ("BlobLinks.cs", "Trace.TraceWarning($\"The upload failed: {ex.GetType().Name}.\");"),
            ("BlobLinks.cs", "Trace.TraceWarning($\"x {ex.GetType().Name}\");"),
            ("BlobLinks.cs", "throw new IOException(\"The upload failed.\");"),
            ("BlobContainerLink.cs", "throw new ArgumentException(\"A blob path has an empty or dot segment.\", nameof(blobPath));"),
        }, sample => Assert.False(NamesALink(sample.Item1, sample.Item2), sample.Item2));
        Assert.Equal(new[] { "Sample.cs:2", "Sample.cs:3" }, Offenders("Sample.cs",
            "int a = 1;\nthrow new IOException(link.SasQuery);\nTrace.TraceWarning(\"x\" +\n request.RequestUri);").ToArray());

        string ui = Path.Combine(RepositoryRoot(), "src", "PoorMansFeed");
        string[] files =
        [
            .. SourceFiles(Path.Combine(core, "BlobStorage")), Path.Combine(RepositoryRoot(), core, "SasQuery.cs"),
            Path.Combine(ui, "BlobLinkPrompt.cs"), Path.Combine(ui, "SettingsPageViewModel.cs"),
            Path.Combine(ui, "SettingsFormModel.cs"),
        ];
        var offenders = files
            .SelectMany(file => Offenders(Path.GetFileName(file), File.ReadAllText(file)))
            .ToList();

        Assert.NotEmpty(SourceFiles(Path.Combine(core, "BlobStorage")));
        Assert.Empty(offenders);
    }

    [Fact]
    public void Blob_Storage_links_never_print_their_SAS()
    {
        // A record's generated ToString prints every member; the read link setting holds a SAS once it is added
        Assert.Null(typeof(BlobContainerLink).GetMethod("<Clone>$"));
        Assert.Null(typeof(BlobUploadLink).GetMethod("<Clone>$"));
        Assert.Null(typeof(BlobReadLink).GetMethod("<Clone>$"));
        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(
            "https://acct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=cw&se=2099-01-01&sig=SENTINEL",
            DateTimeOffset.UnixEpoch);
        Assert.NotNull(check.Link);
        Assert.DoesNotContain("sig", check.Link.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sig", $"{check}", StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL", new SasQuery.Parameter("sig", "sig", "SENTINEL", "SENTINEL").ToString(),
            StringComparison.Ordinal);

        PropertyInfo? readLink = typeof(UserSettings).GetProperty("BlobReadLink");
        if (readLink is null)
            return;

        var settings = new UserSettings();
        readLink.SetValue(settings, "https://acct.blob.core.windows.net/feeds?sv=2026-04-06&sig=SENTINEL");
        Assert.DoesNotContain("SENTINEL", settings.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SecretStores.BlobUploadLinkForCurrentUser(", "src",
        "src/PoorMansFeed.Core/BlobStorage/BlobPublisher.cs")]
    [InlineData("new BlobPublisher(", "src", "src/PoorMansFeed.Core/BlobStorage/BlobPublisher.cs")]
    [InlineData("BlobPublisher.ForCurrentUser(", "src", "src/PoorMansFeed/App.axaml.cs")]
    [InlineData("new HttpClient(", "src/PoorMansFeed.Core/BlobStorage",
        "src/PoorMansFeed.Core/BlobStorage/BlobPublisher.cs")]
    [InlineData(".SendAsync(", "src/PoorMansFeed.Core/BlobStorage",
        "src/PoorMansFeed.Core/BlobStorage/BlobClient.cs")]
    [InlineData("\"blob_uploads\"", "src",
        "src/PoorMansFeed.Core/Config/ConfigStore.cs|src/PoorMansFeed.Core/Config/ConfigSeal.cs")]
    public void Each_Blob_Storage_name_is_used_only_where_it_belongs(string usage, string folder, string allowed)
    {
        // A subset, not an equality, so the rule holds before the file that may use the name is written
        string root = RepositoryRoot();
        var users = SourceFiles(folder)
            .Where(file => File.ReadAllText(file).Contains(usage, StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();

        Assert.Empty(users.Except(allowed.Split('|')));
    }

    [Fact]
    public void The_Blob_Storage_client_follows_no_redirect()
    {
        // .NET forwards a request's headers on a redirect, and the upload link's SAS would follow the request elsewhere
        string? publisher = SourceFiles(Path.Combine("src", "PoorMansFeed.Core", "BlobStorage"))
            .SingleOrDefault(file => Path.GetFileName(file) == "BlobPublisher.cs");
        Assert.NotNull(publisher);
        string text = File.ReadAllText(publisher);

        Assert.Single(text.Split("new HttpClient(").Skip(1));
        Assert.Contains("new HttpClient(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan }", text, StringComparison.Ordinal);
        Assert.False(BlobPublisher.CreateHandler().AllowAutoRedirect);
    }

    [Fact]
    public void The_rolling_list_holds_no_secret_and_no_hash()
    {
        // The list is the user's data, not a secret: it neither reads the key nor signs or hashes what it stores
        string text = File.ReadAllText(SourceFiles("src").Single(file => Path.GetFileName(file) == "AbuseIpDbList.cs"));

        foreach (string name in new[] { "TokenStore", "ISecretStore", "SHA256", "HMAC" })
            Assert.DoesNotContain(name, text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_list_file_is_named_only_by_the_paths_and_the_service()
    {
        var users = SourceFiles("src")
            .Where(file => File.ReadAllText(file).Contains("AbuseIpDbDatabasePath", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["AbuseIpDbService.cs", "AppPaths.cs"], users);
    }

    // A target-typed new( is judged by a family's shape (four arguments) wherever it stands, and a with by the members
    // it sets, whatever its receiver (a call, an indexer), because the sweep can't see a type.
    [Fact]
    public void A_feed_family_with_addresses_is_made_only_by_the_writer()
    {
        var offenders = new List<string>();
        foreach (string file in SourceFiles("src").Where(file => Path.GetFileName(file) != "AbuseIpDbFeedWriter.cs"))
        {
            string text = File.ReadAllText(file);
            if (!text.Contains("AbuseFeedFamily", StringComparison.Ordinal)
                && !text.Contains("WriteFamily(", StringComparison.Ordinal))
            {
                continue;
            }

            string name = Path.GetFileName(file);
            foreach (Match made in Regex.Matches(text, @"\bnew\s+AbuseFeedFamily\s*\("))
            {
                string addresses = AddressesArgument(ArgumentsFrom(text, made.Index + made.Length));
                if (addresses != "[]")
                {
                    offenders.Add($"{name}: new AbuseFeedFamily with addresses {addresses}");
                }
            }

            foreach (Match typed in Regex.Matches(text, @"\bAbuseFeedFamily\??\s+\w+\s*=\s*new\s*\("))
            {
                offenders.Add($"{name}: target-typed {typed.Value}");
            }

            // A target-typed new with the family's four arguments can't be told apart from a family, wherever it stands
            foreach (Match typed in Regex.Matches(text, @"\bnew\s*\("))
            {
                List<string> arguments = ArgumentsFrom(text, typed.Index + typed.Length);
                if (arguments.Count == 4 && AddressesArgument(arguments) != "[]")
                {
                    offenders.Add($"{name}: target-typed new({string.Join(", ", arguments)})");
                }
            }

            // A "with" on a name this file declares as a family is a copy
            var families = Regex.Matches(text, @"\bAbuseFeedFamily\??\s+(\w+)").Select(match => match.Groups[1].Value).ToHashSet();
            foreach (Match copy in Regex.Matches(text, @"(\w+)\s+with\s*\{([^}]*)\}"))
            {
                if (families.Contains(copy.Groups[1].Value))
                {
                    offenders.Add($"{name}: {copy.Value}");
                }
            }

            // So is a "with" of any receiver that sets one of the family's members
            foreach (Match copy in Regex.Matches(text, @"\bwith\s*\{([^}]*)\}"))
            {
                if (Regex.IsMatch(copy.Groups[1].Value, @"\b(IsIpv6|Addresses|ExceptionRemovals|LeftOut)\s*="))
                {
                    offenders.Add($"{name}: {copy.Value}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    // A family's addresses argument: the one named Addresses: if there is one, else the second
    private static string AddressesArgument(List<string> arguments) =>
        arguments.FirstOrDefault(argument => argument.StartsWith("Addresses:", StringComparison.Ordinal)) is { } named
            ? named["Addresses:".Length..].Trim()
            : arguments.Count > 1 ? arguments[1] : "";

    // The top-level arguments of a call whose opening parenthesis ends just before start, each trimmed
    private static List<string> ArgumentsFrom(string text, int start)
    {
        var arguments = new List<string>();
        int depth = 0;
        int from = start;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                {
                    arguments.Add(text[from..i].Trim());
                    return arguments;
                }

                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                arguments.Add(text[from..i].Trim());
                from = i + 1;
            }
        }

        return arguments;
    }

    [Fact]
    public void Tests_never_make_a_real_secret_store()
    {
        // The two platform store tests use throwaway files and Keychain names of their own
        string[] allowed = [Path.GetFileName(ThisFile()), "DpapiSecretStoreTests.cs", "KeychainSecretStoreTests.cs"];
        var offenders = SourceFiles("tests")
            .Where(file => !allowed.Contains(Path.GetFileName(file)))
            .SelectMany(file => RealStores
                .Where(call => File.ReadAllText(file).Contains(call, StringComparison.Ordinal))
                .Select(call => $"{Path.GetFileName(file)}: {call}"))
            .ToList();

        Assert.Empty(offenders);
    }

    // Plain text, not C#: a statement ends early, and a name after that point goes unseen, at a ';' in a '//' comment,
    // at a char literal (';' or '"'), or at a string inside an interpolation hole, whose quotes flip the string state
    private static IEnumerable<(string Text, int Line)> Statements(string text, string opening)
    {
        for (int start = text.IndexOf(opening, StringComparison.Ordinal); start >= 0;
             start = text.IndexOf(opening, start + 1, StringComparison.Ordinal))
        {
            int end = start;
            bool quoted = false;
            for (; end < text.Length && (quoted || text[end] != ';'); end++)
            {
                if (text[end] == '\\' && quoted)
                    end++;
                else if (text[end] == '"')
                    quoted = !quoted;
            }

            yield return (text[start..Math.Min(end, text.Length)], text.AsSpan(0, start).Count('\n') + 1);
        }
    }

    private static IEnumerable<string> SourceFiles(string folder)
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        return Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot(), folder), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(separator + "obj" + separator, StringComparison.Ordinal)
                && !file.Contains(separator + "bin" + separator, StringComparison.Ordinal));
    }

    private static string ThisFile([CallerFilePath] string testFile = "") => testFile;

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new FileInfo(ThisFile()).Directory; directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PoorMansFeed.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("The repository root wasn't found.");
    }
}
