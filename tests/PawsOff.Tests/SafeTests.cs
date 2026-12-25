using System.Text;
using PawsOff.Core;
using PawsOff.Core.Safe;

namespace PawsOff.Tests;

public sealed class SafeTests
{
    private const int Block = SafeFile.Block;

    /// <summary>Файл в памяти. Запись можно оборвать после заданного числа байт, как при пропаже питания.</summary>
    private sealed class Memory(byte[]? data = null) : ISafeBytes
    {
        public byte[] Data = data ?? [];
        public long Left = long.MaxValue;
        public long Written;
        public long Length => Data.Length;

        public int Read(long offset, Span<byte> buffer)
        {
            var size = (int)Math.Clamp(Data.Length - offset, 0, buffer.Length);
            Data.AsSpan((int)Math.Min(offset, Data.Length), size).CopyTo(buffer);
            return size;
        }

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            var size = (int)Math.Min(Left, data.Length);
            if (offset + size > Data.Length)
                Array.Resize(ref Data, (int)offset + size);
            data[..size].CopyTo(Data.AsSpan((int)offset));
            Left -= size;
            Written += size;
            if (size < data.Length)
                throw new IOException("Питание пропало");
        }

        public void SetLength(long length) => Array.Resize(ref Data, (int)length);
        public void Flush() { }
        public void Dispose() { }
    }

    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));

    private static byte[] ReadAll(SafeFile file)
    {
        var data = new byte[file.Length];
        Assert.Equal(data.Length, file.Read(0, data));
        return data;
    }

    [Fact]
    public void Siv_matches_the_rfc()
    {
        var mac = Hex("fffefdfcfbfaf9f8f7f6f5f4f3f2f1f0");
        var ctr = Hex("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
        var associated = Hex("101112131415161718191a1b1c1d1e1f2021222324252627");
        var plain = Hex("112233445566778899aabbccddee");
        var cipher = SafeCrypto.SivEncrypt(ctr, mac, plain, associated);
        Assert.Equal(Hex("85632d07c6e8f37f950acd320a2ecc9340c02b9690c4dc04daef7f6afe5c"), cipher);
        Assert.Equal(plain, SafeCrypto.SivDecrypt(ctr, mac, cipher, associated));
        cipher[20] ^= 1;
        Assert.Null(SafeCrypto.SivDecrypt(ctr, mac, cipher, associated));
    }

    [Fact]
    public void Scrypt_matches_the_rfc()
    {
        Assert.Equal(Hex("fdbabe1c9d3472007856e7190d01e9fe7c6ad7cbc8237830e77376634b3731622eaf30d92e22a3886ff109279d9830dac727afb94a83ee6d8360cbdfa2cc0640"),
            SafeCrypto.Scrypt("password"u8.ToArray(), "NaCl"u8.ToArray(), 1024, 8, 16, 64));
        Assert.Equal(Hex("7023bdcb3afd7348461c06cd81fd38ebfda8fbba904f8e3ea9b543f6545da1f2d5432955613f0fcf62d49705242a9af9e61e85dc0d651e40dfcf017b45575887"),
            SafeCrypto.Scrypt("pleaseletmein"u8.ToArray(), "SodiumChloride"u8.ToArray(), 16384, 8, 1, 64));
    }

    [Fact]
    public void Key_wrap_matches_the_rfc()
    {
        var kek = Hex("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F");
        var key = Hex("00112233445566778899AABBCCDDEEFF000102030405060708090A0B0C0D0E0F");
        var wrapped = SafeCrypto.Wrap(kek, key);
        Assert.Equal(Hex("28C9F404C4B810F4CBCCB35CFB87F8263F5786E2D80ED326CBC7F0E71A99F43BFB988B9B7A02DD21"), wrapped);
        Assert.Equal(key, SafeCrypto.Unwrap(kek, wrapped));
        wrapped[9] ^= 1;
        Assert.Null(SafeCrypto.Unwrap(kek, wrapped));
    }

    [Fact]
    public void Only_the_right_phrase_opens_the_safe()
    {
        var phrase = RecoveryKey.Create();
        using var key = SafeKey.Create();
        var file = key.Lock(phrase);
        using var opened = SafeKey.Unlock(file, phrase);
        Assert.True(opened!.Whole.SequenceEqual(key.Whole));
        Assert.Null(SafeKey.Unlock(file, RecoveryKey.Create()));
        Assert.Throws<SafeDamagedException>(() => SafeKey.Unlock("{}"u8, phrase));
        Assert.Throws<SafeDamagedException>(() => SafeKey.Unlock("мусор"u8, phrase));
        // Подложенный файл не заставит занять гигабайты.
        var greedy = Encoding.UTF8.GetString(file).Replace("\"scryptCostParam\":32768", "\"scryptCostParam\":1073741824");
        Assert.Throws<SafeDamagedException>(() => SafeKey.Unlock(Encoding.UTF8.GetBytes(greedy), phrase));
    }

    [Fact]
    public void Config_is_bound_to_the_key()
    {
        using SafeKey key = SafeKey.Create(), other = SafeKey.Create();
        var config = SafeConfig.Create();
        var token = config.Sign(key);
        Assert.Equal(config, SafeConfig.Read(token, key));
        Assert.Throws<SafeDamagedException>(() => SafeConfig.Read(token, other));
        Assert.Throws<SafeDamagedException>(() => SafeConfig.Read("a.b", key));
    }

    [Fact]
    public void Names_depend_on_the_folder_and_come_back()
    {
        using var key = SafeKey.Create();
        var names = new SafeNames(key, SafeConfig.Create());
        foreach (var name in new[] { "a", "паспорт скан.jpg", "🦝.txt", new string('ы', 200) })
        {
            var cipher = names.Encrypt(name, "");
            Assert.Equal(name, names.Decrypt(cipher, ""));
            Assert.Null(names.Decrypt(cipher, Guid.NewGuid().ToString()));
            Assert.Equal(name.Length == 200, names.IsLong(cipher));
        }

        // Две записи одной буквы для диска одно имя.
        Assert.Equal(names.Encrypt("й", ""), names.Encrypt("и\u0306", ""));
        Assert.Matches(@"^d\\[A-Z2-7]{2}\\[A-Z2-7]{30}$", names.Place(""));
        Assert.Null(names.Decrypt("мусор.c9r", ""));
        Assert.Null(names.Decrypt(names.Encrypt(@"..\зло.exe", ""), ""));
        Assert.ThrowsAny<ArgumentException>(() => names.Encrypt("\ud800", ""));
    }

    /// <summary>Случайные записи, обрезания и рост сверяем с обычным массивом, после каждой пачки открываем файл заново.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Behaves_like_a_plain_file(int seed)
    {
        using var key = SafeKey.Create();
        var random = new Random(seed);
        var disk = new Memory();
        var plain = Array.Empty<byte>();
        for (var round = 0; round < 25; round++)
        {
            using var file = new SafeFile(disk, key);
            for (var step = 0; step < 12; step++)
            {
                // Чаще у границ блоков: ошибки живут там.
                var at = random.Next(2) == 0 ? random.Next(5 * Block) : Math.Max(0, random.Next(5) * Block + random.Next(-2, 3));
                if (random.Next(4) == 0)
                {
                    file.SetLength(at);
                    Array.Resize(ref plain, at);
                }
                else
                {
                    var data = new byte[random.Next(3) == 0 ? random.Next(3 * Block) : random.Next(5000)];
                    random.NextBytes(data);
                    file.Write(at, data);
                    if (data.Length > 0 && at + data.Length > plain.Length)
                        Array.Resize(ref plain, at + data.Length);
                    data.CopyTo(plain.AsSpan(data.Length > 0 ? at : 0));
                }

                Assert.Equal(plain.Length, file.Length);
                var from = random.Next(plain.Length + 1);
                var part = new byte[random.Next(2 * Block)];
                var read = file.Read(from, part);
                Assert.Equal(Math.Min(part.Length, plain.Length - from), read);
                Assert.True(part.AsSpan(0, read).SequenceEqual(plain.AsSpan(from, read)));
            }

            file.Complete();
            Assert.Equal(SafeFile.SealedLength(plain.Length), disk.Length);
            Assert.Equal(plain.Length, SafeFile.PlainLength(disk.Length));
            using var again = new SafeFile(disk, key);
            Assert.True(ReadAll(again).AsSpan().SequenceEqual(plain));
        }
    }

    [Fact]
    public void Growing_a_file_in_advance_does_not_write_it_twice()
    {
        using var key = SafeKey.Create();
        var disk = new Memory();
        using var file = new SafeFile(disk, key);
        file.SetLength(100 * Block);
        // Только заголовок.
        Assert.InRange(disk.Written, 0, 100);
        Assert.Equal(100 * Block, file.Length);
        for (var i = 0; i < 100; i++)
            file.Write(i * Block, new byte[Block]);
        Assert.Equal(SafeFile.SealedLength(100 * Block), disk.Written);
    }

    [Fact]
    public void Copy_cut_short_is_damaged_and_not_just_shorter()
    {
        using var key = SafeKey.Create();
        var disk = new Memory();
        var file = new SafeFile(disk, key);
        file.SetLength(5 * Block + 10);
        file.Write(0, new byte[2 * Block]);
        // Питание пропало: Complete никто не позвал.
        var after = new SafeFile(new Memory([.. disk.Data]), key);
        Assert.Equal(5 * Block + 10, after.Length);
        Assert.Equal(Block, after.Read(Block, new byte[Block]));
        Assert.Throws<SafeDamagedException>(() => after.Read(2 * Block, new byte[10]));
        Assert.Throws<SafeDamagedException>(() => after.Read(5 * Block, new byte[10]));

        // Передумали и сделали короче: лишнего места не остаётся.
        file.SetLength(3 * Block);
        Assert.Equal(SafeFile.SealedLength(3 * Block), disk.Length);

        // Дописывают в конец старого файла: прежнее не портим.
        var log = new Memory();
        using (var first = new SafeFile(log, key))
            first.Write(0, new byte[100]);
        new SafeFile(log, key).SetLength(Block * 3);
        Assert.Equal(100, new SafeFile(log, key).Read(0, new byte[200]));
    }

    private static (Memory Disk, byte[] Plain) Sample(SafeKey key, int size)
    {
        var plain = new byte[size];
        new Random(7).NextBytes(plain);
        var disk = new Memory();
        using var file = new SafeFile(disk, key);
        file.Write(0, plain);
        return (disk, plain);
    }

    [Fact]
    public void Damaged_block_fails_and_its_neighbours_survive()
    {
        using var key = SafeKey.Create();
        var (disk, plain) = Sample(key, 3 * Block);
        disk.Data[SafeFile.SealedLength(Block) + 100] ^= 1;
        using var file = new SafeFile(disk, key);
        var part = new byte[Block];
        Assert.Throws<SafeDamagedException>(() => file.Read(Block, part));
        Assert.Throws<SafeDamagedException>(() => file.Write(Block + 5, new byte[1]));
        foreach (var i in new[] { 0, 2 })
        {
            Assert.Equal(Block, file.Read(i * Block, part));
            Assert.True(part.AsSpan().SequenceEqual(plain.AsSpan(i * Block, Block)));
        }

        // Записанный заново целиком снова читается.
        file.Write(Block, plain.AsSpan(Block, Block));
        Assert.True(ReadAll(file).AsSpan().SequenceEqual(plain));
    }

    [Fact]
    public void Blocks_cannot_be_moved_or_borrowed()
    {
        using var key = SafeKey.Create();
        var (disk, _) = Sample(key, 3 * Block);
        var (other, _) = Sample(key, 3 * Block);
        const int header = 68, whole = Block + 28;
        var swapped = disk.Data.ToArray();
        disk.Data.AsSpan(header, whole).CopyTo(swapped.AsSpan(header + whole));
        using (var file = new SafeFile(new Memory(swapped), key))
            Assert.Throws<SafeDamagedException>(() => file.Read(Block, new byte[1]));
        other.Data.AsSpan(header, whole).CopyTo(disk.Data.AsSpan(header));
        using (var file = new SafeFile(disk, key))
            Assert.Throws<SafeDamagedException>(() => file.Read(0, new byte[1]));
    }

    [Fact]
    public void Broken_header_or_other_key_is_not_an_empty_file()
    {
        using SafeKey key = SafeKey.Create(), stranger = SafeKey.Create();
        var (disk, _) = Sample(key, 100);
        Assert.Throws<SafeDamagedException>(() => new SafeFile(disk, stranger));
        Assert.Throws<SafeDamagedException>(() => new SafeFile(new Memory(disk.Data[..40]), key));
        disk.Data[3] ^= 1;
        Assert.Throws<SafeDamagedException>(() => new SafeFile(disk, key));
    }

    /// <summary>
    /// Питание пропадает на каждом возможном месте дозаписи и правки. Что лежало в других блоках, должно остаться, а
    /// тронутый блок либо цел, либо честно не читается. Мусора вместо данных быть не может.
    /// </summary>
    [Fact]
    public void Power_loss_never_gives_garbage()
    {
        using var key = SafeKey.Create();
        var (sample, plain) = Sample(key, 2 * Block + 500);
        var fresh = new byte[Block + 700];
        new Random(8).NextBytes(fresh);
        foreach (var at in new[] { plain.Length, Block - 300 })
        {
            var after = new byte[Math.Max(plain.Length, at + fresh.Length)];
            plain.CopyTo(after, 0);
            fresh.CopyTo(after, at);
            var touched = at / Block;
            var full = new Memory(sample.Data.ToArray());
            using (var file = new SafeFile(full, key))
                file.Write(at, fresh);
            for (var cut = 0; cut < full.Written; cut += 997)
            {
                var disk = new Memory(sample.Data.ToArray()) { Left = cut };
                using (var file = new SafeFile(disk, key))
                    Assert.Throws<IOException>(() => file.Write(at, fresh));
                disk.Left = long.MaxValue;
                using var left = new SafeFile(disk, key);
                for (var block = 0; block * (long)Block < left.Length; block++)
                {
                    var part = new byte[Block];
                    int size;
                    try
                    {
                        size = left.Read(block * (long)Block, part);
                    }
                    catch (SafeDamagedException)
                    {
                        Assert.True(block >= touched, $"обрыв на {cut}: пропал нетронутый блок {block}");
                        continue;
                    }

                    var from = block * Block;
                    bool Same(byte[] whole) => from + size <= whole.Length && part.AsSpan(0, size).SequenceEqual(whole.AsSpan(from, size));
                    Assert.True(Same(plain) || Same(after), $"обрыв на {cut}: мусор в блоке {block}");
                }
            }
        }
    }

    private static void Put(SafeStore store, string path, string text)
    {
        using var file = store.OpenFile(store.Find(path) ?? store.CreateFile(path), write: true);
        file.SetLength(0);
        file.Write(0, Encoding.UTF8.GetBytes(text));
        file.Complete();
    }

    private static string Get(SafeStore store, string path)
    {
        using var file = store.OpenFile(store.Find(path)!, write: false);
        return Encoding.UTF8.GetString(ReadAll(file));
    }

    [Fact]
    public void Tree_survives_reopening()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-safe").FullName;
        try
        {
            var phrase = RecoveryKey.Create();
            var longName = new string('ж', 200);
            using (var store = SafeStore.Create(root, phrase))
            {
                store.CreateFolder("Документы");
                store.CreateFolder(@"Документы\" + longName);
                Put(store, @"Документы\Паспорт.txt", "один");
                Put(store, @"документы\" + longName + @"\" + longName + ".txt", "два");
                Assert.Throws<IOException>(() => store.CreateFile(@"ДОКУМЕНТЫ\паспорт.TXT"));
                Assert.Throws<IOException>(() => store.Delete("Документы"));
                Assert.Throws<IOException>(() => store.CreateFile("a:b"));
            }

            Assert.Null(SafeStore.Open(root, RecoveryKey.Create()));
            Assert.Throws<IOException>(() => SafeStore.Create(root, phrase));
            using (var store = SafeStore.Open(root, phrase)!)
            {
                Assert.Equal("один", Get(store, @"документы\ПАСПОРТ.txt"));
                Assert.Equal("два", Get(store, $@"Документы\{longName}\{longName}.txt"));
                Assert.Empty(store.Unreadable);

                // Так сохраняет Word: рядом временный файл, потом он встаёт на место прежнего.
                Put(store, @"Документы\~tmp", "три");
                Assert.Throws<IOException>(() => store.Move(@"Документы\~tmp", @"Документы\паспорт.txt", replace: false));
                store.Move(@"Документы\~tmp", @"Документы\паспорт.txt", replace: true);
                store.Move(@"Документы\паспорт.txt", @"Документы\ПАСПОРТ.txt", replace: false);
                // Длинные имена в короткие и обратно, папка с содержимым.
                store.Move($@"Документы\{longName}\{longName}.txt", $@"Документы\{longName}\коротко.txt", replace: false);
                store.Move($@"Документы\{longName}", "Архив", replace: false);
                store.Move(@"Архив\коротко.txt", $@"Архив\{longName}", replace: false);
                Assert.Throws<IOException>(() => store.Move("Архив", @"Архив\внутрь", replace: false));
            }

            using (var store = SafeStore.Open(root, phrase)!)
            {
                Assert.Equal(["Архив", "Документы"], store.List("").Select(n => n.Name).Order());
                Assert.Equal("ПАСПОРТ.txt", Assert.Single(store.List("Документы")).Name);
                Assert.Equal("три", Get(store, @"Документы\паспорт.txt"));
                Assert.Equal("два", Get(store, $@"Архив\{longName}"));
                store.Delete($@"Архив\{longName}");
                store.Delete("Архив");
                store.Delete(@"Документы\ПАСПОРТ.txt");
                store.Delete("Документы");
                Assert.Empty(store.Unreadable);
            }

            // Ничего лишнего: настройки, ключ и пустой корень с копией номера.
            Assert.Equal(3, Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Foreign_file_in_the_safe_is_reported_not_hidden()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-safe").FullName;
        try
        {
            var phrase = RecoveryKey.Create();
            using (var store = SafeStore.Create(root, phrase))
                store.CreateFolder("Папка");
            var place = Path.GetDirectoryName(Directory.EnumerateFiles(root, SafeNames.FolderFile, SearchOption.AllDirectories).Single())!;
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(place)!, "чужой.txt"), "");
            File.WriteAllText(Path.Combine(place, SafeNames.FolderFile), @"..\..\Windows");
            using var opened = SafeStore.Open(root, phrase)!;
            Assert.Empty(opened.List(""));
            Assert.Equal(2, opened.Unreadable.Count);
            Assert.True(opened.HasUnreadable(""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Only_a_safe_without_files_is_empty()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-safe").FullName;
        try
        {
            var phrase = RecoveryKey.Create();
            using (var store = SafeStore.Create(root, phrase))
            {
                Assert.True(store.IsEmpty());
                store.CreateFolder("$RECYCLE.BIN");
                store.CreateFolder(@"$RECYCLE.BIN\S-1");
                Put(store, @"$RECYCLE.BIN\S-1\" + new string('ж', 200), "удалён");
                store.CreateFolder(@"Папка");
                Assert.True(store.IsEmpty());
                Put(store, @"Папка\a.txt", "цел");
                Assert.False(store.IsEmpty());
                // Ссылка на папку пропала: в дереве её нет, а файл в ней цел.
                Directory.Delete(store.Find("Папка")!.Cipher, recursive: true);
            }

            using (var store = SafeStore.Open(root, phrase)!)
            {
                Assert.Null(store.Find("Папка"));
                Assert.False(store.IsEmpty());
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Names_from_a_mac_are_found_and_a_taken_name_is_not_overwritten()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-safe").FullName;
        try
        {
            var phrase = RecoveryKey.Create();
            using (var store = SafeStore.Create(root, phrase))
            {
                store.CreateFolder("и\u0306");
                Put(store, "и\u0306\\е\u0308.txt", "мак");
                Assert.Equal("мак", Get(store, "\u0439\\\u0451.txt"));
                Assert.Equal("мак", Get(store, "и\u0306\\е\u0308.txt"));
                Put(store, "a.txt", "малая");
            }

            // Так сейф заполняют там, где «a» и «A» разные файлы.
            using (var store = SafeStore.Open(root, phrase)!)
            {
                Put(store, "x", "большая");
                var small = store.Find("a.txt")!.Data;
                File.Move(small, small + ".aside");
                store.Move("x", "tmp", replace: false);
            }

            using (var store = SafeStore.Open(root, phrase)!)
                store.Move("tmp", "A.txt", replace: false);
            File.Move(Directory.EnumerateFiles(root, "*.aside", SearchOption.AllDirectories).Single(), Directory.EnumerateFiles(root, "*.aside", SearchOption.AllDirectories).Single()[..^6]);
            using (var store = SafeStore.Open(root, phrase)!)
            {
                var second = store.List("").Single(n => n.Name.EndsWith(" (2).txt", StringComparison.Ordinal));
                var (first, hidden) = second.Name.StartsWith('A') ? ("a.txt", "A.txt") : ("A.txt", "a.txt");
                var kept = Get(store, second.Name);
                store.Delete(first);
                Put(store, "y", "новая");
                Assert.Throws<IOException>(() => store.Move("y", hidden, replace: true));
                Assert.Equal(kept, Get(store, second.Name));
                Assert.Equal("новая", Get(store, "y"));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_finds_files_cut_short_by_a_power_failure()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-safe").FullName;
        try
        {
            using var store = SafeStore.Create(root, RecoveryKey.Create());
            store.CreateFolder("Папка");
            foreach (var name in new[] { "целый", "нули", "хвост", @"Папка\пустой", "без заголовка" })
            {
                using var file = store.OpenFile(store.CreateFile(name), write: true);
                if (!name.EndsWith("пустой", StringComparison.Ordinal))
                    file.Write(0, new byte[SafeFile.Block * 2 + 100]);
                file.Complete();
            }

            string Data(string name) => store.Find(name)!.Data;
            // Размер на диск успел, а содержимое нет: так выглядел файл после настоящего выключения.
            using (var file = File.OpenWrite(Data("нули")))
            {
                file.Position = SafeFile.Block + 200;
                file.Write(new byte[file.Length - file.Position]);
            }

            using (var file = File.OpenWrite(Data("хвост")))
                file.SetLength(SafeFile.SealedLength(SafeFile.Block) + 5);
            using (var file = File.OpenWrite(Data("без заголовка")))
                file.SetLength(0);

            Assert.Equal(["без заголовка", "нули", "хвост"], SafeCheck.Run(store, _ => true).Select(d => d.Path).Order(StringComparer.Ordinal));
            Assert.Equal("нули", Assert.Single(SafeCheck.Run(store, d => d == Data("нули"))).Path);
            long read = 0;
            SafeCheck.Run(store, d => d == Data("целый"), read: more => read += more);
            // Без заголовка файла.
            Assert.InRange(read, new FileInfo(Data("целый")).Length - 100, new FileInfo(Data("целый")).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Для сверки с настоящим Cryptomator: PAWSOFF_SAFE_MAKE создаёт сейф, PAWSOFF_SAFE_READ проверяет то, что в него
    /// дописал Cryptomator. Без переменных ничего не делает.
    /// </summary>
    [Fact]
    public void Exchange_with_cryptomator()
    {
        const string phrase = "TEST-ONLY-PHRASE";
        var big = new byte[5 * Block + 123];
        new Random(1).NextBytes(big);
        var longName = new string('ж', 200) + ".txt";
        if (Environment.GetEnvironmentVariable("PAWSOFF_SAFE_MAKE") is { Length: > 0 } make)
        {
            using var store = SafeStore.Create(make, phrase);
            store.CreateFolder("Папка");
            store.CreateFolder(@"Папка\Внутри");
            Put(store, "привет.txt", "Привет из Pawsoff");
            Put(store, "пусто.txt", "");
            Put(store, @"Папка\Внутри\" + longName, "длинное имя");
            using var file = store.OpenFile(store.CreateFile(@"Папка\big.bin"), write: true);
            file.Write(0, big);
            file.Complete();
        }

        if (Environment.GetEnvironmentVariable("PAWSOFF_SAFE_READ") is { Length: > 0 } read)
        {
            using var store = SafeStore.Open(read, phrase)!;
            Assert.Equal("Привет из Cryptomator", Get(store, @"Обратно\привет.txt").Trim('\uFEFF', '\r', '\n'));
            Assert.Equal("", Get(store, @"Обратно\пусто.txt"));
            // Наш файл, который Cryptomator перенёс из корня.
            Assert.Equal("Привет из Pawsoff", Get(store, @"Папка\переехал.txt"));
            Assert.Null(store.Find("привет.txt"));
            Assert.Equal("длинное имя", Get(store, @"Обратно\" + longName));
            using var file = store.OpenFile(store.Find(@"Обратно\big.bin")!, write: false);
            Assert.True(ReadAll(file).AsSpan().SequenceEqual(big));
            Assert.Empty(store.Unreadable);
        }
    }
}
