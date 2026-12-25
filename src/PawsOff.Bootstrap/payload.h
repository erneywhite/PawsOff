// Что лежит в ресурсе PAYLOAD: шапка, размеры сжатых кусков, список файлов, сами куски.
// Одинаковые файлы окна, службы и стража указывают на одно место в распакованном потоке.
#pragma once
#include <cstdint>

constexpr uint64_t PayloadMagic = 0x3130464653574150; // "PAWSFF01"
constexpr uint32_t BlockSize = 24u << 20;
constexpr wchar_t PayloadName[] = L"PAYLOAD";

#pragma pack(push, 1)
struct PayloadHead
{
    uint64_t magic;
    uint64_t total;     // распакованный поток целиком
    uint32_t blocks;    // за шапкой столько uint32_t: размер каждого сжатого куска
    uint32_t files;     // потом записи FileHead, за каждой её путь
};

struct FileHead
{
    uint64_t offset, size;
    uint32_t chars;     // длина пути в wchar_t, без нуля в конце
};
#pragma pack(pop)
