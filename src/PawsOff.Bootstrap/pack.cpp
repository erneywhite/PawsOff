// pack.exe <пускач> <папка с файлами> <готовый установщик>
#include <windows.h>
#include <compressapi.h>
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <string>
#include <thread>
#include <vector>
#include "payload.h"

namespace fs = std::filesystem;
using Bytes = std::vector<char>;

static int fail(const char* what)
{
    fprintf(stderr, "pack: %s, код %lu\n", what, GetLastError());
    return 1;
}

static Bytes read(const fs::path& path)
{
    std::ifstream in(path, std::ios::binary | std::ios::ate);
    Bytes data(static_cast<size_t>(in.tellg()));
    in.seekg(0).read(data.data(), data.size());
    if (!in && !data.empty())
        throw std::runtime_error("не читается " + path.string());
    return data;
}

template <class T> static void put(Bytes& out, const T* value, size_t count = 1)
{
    auto bytes = reinterpret_cast<const char*>(value);
    out.insert(out.end(), bytes, bytes + sizeof(T) * count);
}

static bool squeeze(const char* data, size_t size, Bytes& out)
{
    COMPRESSOR_HANDLE compressor;
    if (!CreateCompressor(COMPRESS_ALGORITHM_LZMS, nullptr, &compressor))
        return false;
    DWORD block = BlockSize;
    SetCompressorInformation(compressor, COMPRESS_INFORMATION_CLASS_BLOCK_SIZE, &block, sizeof block);
    out.resize(size + size / 8 + 4096);
    SIZE_T packed = 0;
    auto done = Compress(compressor, data, size, out.data(), out.size(), &packed);
    CloseCompressor(compressor);
    out.resize(packed);
    return done;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 4)
        return 2;
    try
    {
        fs::path stub = argv[1], root = argv[2], target = argv[3];
        std::vector<fs::path> paths;
        for (auto& entry : fs::recursive_directory_iterator(root))
            if (entry.is_regular_file())
                paths.push_back(entry.path());
        // Похожие файлы рядом сжимаются лучше.
        std::sort(paths.begin(), paths.end(), [](auto& a, auto& b) {
            return std::pair(a.extension().wstring(), a.filename().wstring()) < std::pair(b.extension().wstring(), b.filename().wstring()); });

        Bytes stream, list;
        std::multimap<size_t, uint64_t> seen; // размер → где лежит
        for (auto& path : paths)
        {
            auto data = read(path);
            uint64_t offset = stream.size();
            auto [from, to] = seen.equal_range(data.size());
            auto same = std::find_if(from, to, [&](auto& s) { return std::equal(data.begin(), data.end(), stream.begin() + s.second); });
            if (same != to)
                offset = same->second;
            else
            {
                stream.insert(stream.end(), data.begin(), data.end());
                seen.emplace(data.size(), offset);
            }
            auto name = fs::relative(path, root).wstring();
            FileHead head{ offset, data.size(), static_cast<uint32_t>(name.size()) };
            put(list, &head);
            put(list, name.data(), name.size());
        }

        size_t count = (stream.size() + BlockSize - 1) / BlockSize;
        std::vector<Bytes> blocks(count);
        std::vector<char> ok(count);
        std::vector<std::thread> workers;
        std::atomic<size_t> next = 0;
        for (unsigned i = 0; i < std::clamp(std::thread::hardware_concurrency() / 2, 1u, 6u); i++)
            workers.emplace_back([&] {
                for (size_t n; (n = next++) < count;)
                    ok[n] = squeeze(stream.data() + n * BlockSize, std::min<size_t>(BlockSize, stream.size() - n * BlockSize), blocks[n]);
            });
        for (auto& worker : workers)
            worker.join();
        if (std::find(ok.begin(), ok.end(), 0) != ok.end())
            return fail("не сжалось");

        Bytes out;
        PayloadHead head{ PayloadMagic, stream.size(), static_cast<uint32_t>(count), static_cast<uint32_t>(paths.size()) };
        put(out, &head);
        for (auto& block : blocks)
        {
            auto size = static_cast<uint32_t>(block.size());
            put(out, &size);
        }
        put(out, list.data(), list.size());
        for (auto& block : blocks)
            put(out, block.data(), block.size());

        fs::copy_file(stub, target, fs::copy_options::overwrite_existing);
        auto update = BeginUpdateResourceW(target.c_str(), FALSE);
        if (!update || !UpdateResourceW(update, RT_RCDATA, PayloadName, 0, out.data(), static_cast<DWORD>(out.size())) || !EndUpdateResourceW(update, FALSE))
            return fail("ресурс не записался");
        printf("файлов %zu, распаковано %zu МБ, внутри %zu МБ\n", paths.size(), stream.size() >> 20, out.size() >> 20);
        return 0;
    }
    catch (const std::exception& ex)
    {
        fprintf(stderr, "pack: %s\n", ex.what());
        return 1;
    }
}
