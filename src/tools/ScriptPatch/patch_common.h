#pragma once
#include <windows.h>
#include <bcrypt.h>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>
#include <stdexcept>
#include <algorithm>

namespace rika {
namespace fs = std::filesystem;
inline fs::path ModulePath(HMODULE module = nullptr) {
    wchar_t path[32768]{}; auto size = GetModuleFileNameW(module, path, 32768);
    if (!size || size >= 32768) throw std::runtime_error("module");
    return fs::path(path);
}
inline bool PlainFile(const fs::path& file) {
    auto attributes = GetFileAttributesW(file.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT));
}
inline fs::path LauncherDataRoot() {
    auto parent = ModulePath().parent_path(); auto data = parent / L"RikaPatchData";
    auto attr = GetFileAttributesW(data.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) && !(attr & FILE_ATTRIBUTE_REPARSE_POINT) ? data : parent;
}
inline bool Hex(const std::string& text) {
    return text.size() == 64 && std::all_of(text.begin(), text.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); });
}
class Hash {
    BCRYPT_ALG_HANDLE algorithm{}; BCRYPT_HASH_HANDLE hash{}; std::vector<unsigned char> memory;
public:
    Hash() {
        DWORD size{}, copied{};
        try {
            if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0 ||
                BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&size), sizeof(size), &copied, 0) < 0 || size > 65536)
                throw std::runtime_error("hash");
            memory.resize(size);
            if (BCryptCreateHash(algorithm, &hash, memory.data(), size, nullptr, 0, 0) < 0) throw std::runtime_error("hash");
        } catch(...) { if(algorithm)BCryptCloseAlgorithmProvider(algorithm,0);throw; }
    }
    ~Hash() { if (hash) BCryptDestroyHash(hash); if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0); }
    void Add(const void* bytes, ULONG size) { if (BCryptHashData(hash, (PUCHAR)bytes, size, 0) < 0) throw std::runtime_error("hash"); }
    std::string Finish() {
        unsigned char value[32]{};
        if (BCryptFinishHash(hash, value, sizeof(value), 0) < 0) throw std::runtime_error("hash");
        std::string result; static const char digits[] = "0123456789abcdef";
        for (auto c : value) { result += digits[c >> 4]; result += digits[c & 15]; }
        return result;
    }
};
inline std::string FileHash(const fs::path& file, unsigned long long maximum) {
    if (!PlainFile(file) || fs::file_size(file) > maximum) throw std::runtime_error("file");
    std::ifstream input(file, std::ios::binary); if (!input) throw std::runtime_error("file");
    Hash hash; char buffer[65536];
    while (input.read(buffer, sizeof(buffer)) || input.gcount()) hash.Add(buffer, (ULONG)input.gcount());
    if (!input.eof()) throw std::runtime_error("read");
    return hash.Finish();
}
struct EmbeddedMetadata {
    bool found = false;
    bool hasTunnels = false;
    std::wstring config, resources;
    std::vector<unsigned char> tunnels;
};
// Replacement-mode patches carry their metadata at the end of the patch DLL
// itself instead of a launcher; the DLL sets this before reading settings.
inline fs::path& MetadataSource() { static fs::path value; return value; }
inline EmbeddedMetadata ReadEmbeddedMetadata(const fs::path& root) {
    auto file = MetadataSource();
    if (file.empty()) {
        file = root / L"RikaPatchLauncher.exe";
        if (!PlainFile(file) && root.filename() == L"RikaPatchData") file = root.parent_path() / L"RikaPatchLauncher.exe";
    }
    if (!PlainFile(file)) return {};
    auto size = fs::file_size(file); if (size < 16 || size > 16ull * 1024 * 1024) return {};
    std::ifstream in(file, std::ios::binary); if (!in) throw std::runtime_error("metadata");
    char magic[8]{};
    in.seekg((std::streamoff)size - 8);
    if (!in.read(magic, 8)) throw std::runtime_error("metadata");
    if (!memcmp(magic, "RIKAMET2", 8)) {
        if (size < 20) return {};
        in.seekg((std::streamoff)size - 20);
        unsigned int configSize{}, resourceSize{}, tunnelSize{};
        if (!in.read((char*)&configSize, 4) || !in.read((char*)&resourceSize, 4) || !in.read((char*)&tunnelSize, 4)) throw std::runtime_error("metadata");
        if (!configSize || configSize > 1048576 || resourceSize > 1048576 || tunnelSize > 65536 ||
            (configSize | resourceSize) % 2 || tunnelSize % 4 ||
            (unsigned long long)configSize + resourceSize + tunnelSize > size - 20) throw std::runtime_error("metadata-size");
        in.seekg((std::streamoff)(size - 20 - configSize - resourceSize - tunnelSize));
        EmbeddedMetadata result; result.found = true; result.hasTunnels = true;
        result.config.resize(configSize / 2); result.resources.resize(resourceSize / 2); result.tunnels.resize(tunnelSize);
        if (!in.read((char*)result.config.data(), configSize) ||
            (resourceSize && !in.read((char*)result.resources.data(), resourceSize)) ||
            (tunnelSize && !in.read((char*)result.tunnels.data(), tunnelSize))) throw std::runtime_error("metadata-read");
        return result;
    }
    if (memcmp(magic, "RIKAMETA", 8)) return {};
    in.seekg((std::streamoff)size - 16);
    unsigned int configSize{}, resourceSize{};
    if (!in.read((char*)&configSize, 4) || !in.read((char*)&resourceSize, 4)) throw std::runtime_error("metadata");
    if (!configSize || configSize > 1048576 || resourceSize > 1048576 || (configSize | resourceSize) % 2 ||
        (unsigned long long)configSize + resourceSize > size - 16) throw std::runtime_error("metadata-size");
    in.seekg((std::streamoff)(size - 16 - configSize - resourceSize));
    EmbeddedMetadata result; result.found = true; result.config.resize(configSize / 2); result.resources.resize(resourceSize / 2);
    if (!in.read((char*)result.config.data(), configSize) || (resourceSize && !in.read((char*)result.resources.data(), resourceSize))) throw std::runtime_error("metadata-read");
    return result;
}
inline std::wstring SectionSetting(const fs::path& root, const wchar_t* section, const wchar_t* name) {
    auto metadata = ReadEmbeddedMetadata(root);
    if (metadata.found) {
        std::wistringstream input(metadata.config); std::wstring line; bool selected = false;
        while (std::getline(input, line)) {
            if (!line.empty() && line.back() == L'\r') line.pop_back();
            if (line.size() >= 2 && line.front() == L'[' && line.back() == L']') { selected = _wcsicmp(line.substr(1, line.size()-2).c_str(), section) == 0; continue; }
            if (!selected) continue;
            auto pos = line.find(L'='); if (pos == std::wstring::npos || _wcsicmp(line.substr(0, pos).c_str(), name)) continue;
            auto value = line.substr(pos + 1); if (value.size() >= 511) throw std::runtime_error("config"); return value;
        }
        return {};
    }
    wchar_t value[512]{}; auto file = root / L"RikaPatch.ini";
    auto size = GetPrivateProfileStringW(section, name, L"", value, 512, file.c_str());
    if (size >= 511) throw std::runtime_error("config");
    return value;
}
inline std::wstring Setting(const fs::path& root, const wchar_t* name) { return SectionSetting(root, L"Patch", name); }
inline std::string Ascii(const std::wstring& text) {
    std::string result;
    for (auto c : text) { if (c > 127) throw std::runtime_error("ascii"); result += (char)c; }
    return result;
}
inline unsigned long long ParseDigits(const std::wstring& text, unsigned long long maxVal) {
    if (text.empty() || text.size() > 12 || !std::all_of(text.begin(), text.end(), [](wchar_t c) { return c >= L'0' && c <= L'9'; }))
        throw std::runtime_error("map");
    auto value = std::stoull(text);
    if (value > maxVal) throw std::runtime_error("map");
    return value;
}
inline fs::path CustomFont(const fs::path& root) {
    auto name=Setting(root,L"FontFile");if(name.empty())return {};
    if(name!=L"custom.ttf"&&name!=L"custom.otf")throw std::runtime_error("font-name");
    auto expected=Ascii(Setting(root,L"FontSha256"));
    auto file=PlainFile(root/name)?(root/name):(root/L"font"/name);
    if(!Hex(expected)||FileHash(file,64ull*1024*1024)!=expected)throw std::runtime_error("font-changed");
    return file;
}
struct Entry {
    std::string source, payloadHash, file;
    unsigned long long offset = 0;
    unsigned int size = 0;
    bool packed = false;
};
inline std::vector<Entry> Map(const fs::path& root) {
    // New patches pack scripts into RikaPatch.pak and embed metadata into RikaPatchLauncher.exe.
    // Older standalone patches continue to use scripts/*.mdf or patch-map.txt.
    auto countText = Setting(root, L"MapCount");
    if (!countText.empty()) {
        if ((!ReadEmbeddedMetadata(root).found && !PlainFile(root / L"RikaPatch.ini")) || countText.size() > 3 ||
            !std::all_of(countText.begin(), countText.end(), [](wchar_t c) { return c >= L'0' && c <= L'9'; })) throw std::runtime_error("map");
        int count = std::stoi(countText); if (count < 1 || count > 256) throw std::runtime_error("map");
        auto pakFile = Setting(root, L"PakFile");
        bool usePak = !pakFile.empty();
        if (usePak && pakFile != L"RikaPatch.pak") throw std::runtime_error("pak-name");
        unsigned long long expectedOffset = 0;
        std::vector<Entry> result;
        for (int i = 1; i <= count; ++i) {
            wchar_t number[5]{}; swprintf_s(number, L"%04d", i);
            auto sourceName = std::wstring(L"Source") + number;
            auto hashName = std::wstring(L"Hash") + number;
            Entry entry;
            entry.source = Ascii(SectionSetting(root, L"Scripts", sourceName.c_str()));
            entry.payloadHash = Ascii(SectionSetting(root, L"Scripts", hashName.c_str()));
            if (!Hex(entry.source) || !Hex(entry.payloadHash) ||
                std::any_of(result.begin(), result.end(), [&](const Entry& e) { return e.source == entry.source; })) throw std::runtime_error("map");
            if (usePak) {
                auto offsetName = std::wstring(L"Offset") + number;
                auto sizeName = std::wstring(L"Size") + number;
                auto offset = ParseDigits(SectionSetting(root, L"Scripts", offsetName.c_str()), 512ull * 1024 * 1024);
                auto sz = ParseDigits(SectionSetting(root, L"Scripts", sizeName.c_str()), 32ull * 1024 * 1024);
                if (offset != expectedOffset || sz < 8 || expectedOffset + sz > 512ull * 1024 * 1024) throw std::runtime_error("map");
                entry.packed = true;
                entry.offset = offset;
                entry.size = (unsigned int)sz;
                entry.file = "RikaPatch.pak";
                expectedOffset += sz;
            } else {
                entry.packed = false;
                entry.file = Ascii(number) + ".mdf";
            }
            result.push_back(entry);
        }
        return result;
    }
    auto path = root / L"patch-map.txt";
    if (!PlainFile(path) || fs::file_size(path) > 65536) throw std::runtime_error("map");
    std::ifstream input(path); if (!input) throw std::runtime_error("map");
    std::vector<Entry> result; std::string line;
    while (std::getline(input, line)) {
        if (line.empty()) continue;
        std::istringstream row(line); Entry entry; std::string extra;
        if (!(row >> entry.source >> entry.payloadHash >> entry.file) || row >> extra || !Hex(entry.source) || !Hex(entry.payloadHash) ||
            entry.file.size() != 8 || entry.file.substr(4) != ".mdf" || !std::all_of(entry.file.begin(), entry.file.begin()+4, [](char c) { return c >= '0' && c <= '9'; }) ||
            std::any_of(result.begin(), result.end(), [&](const Entry& e) { return e.source == entry.source || e.file == entry.file; })) throw std::runtime_error("map");
        result.push_back(entry); if (result.size() > 256) throw std::runtime_error("map");
    }
    if (result.empty()) throw std::runtime_error("map");
    return result;
}
inline void VerifyScripts(const fs::path& root, const std::vector<Entry>& entries) {
    if (entries.empty()) throw std::runtime_error("map");
    if (entries[0].packed) {
        auto pakPath = root / L"RikaPatch.pak";
        auto pakExpected = Ascii(Setting(root, L"PakSha256"));
        auto totalExpected = entries.back().offset + entries.back().size;
        if (!Hex(pakExpected) || !PlainFile(pakPath) || fs::file_size(pakPath) != totalExpected)
            throw std::runtime_error("payload-changed");
        std::ifstream input(pakPath, std::ios::binary);
        if (!input) throw std::runtime_error("payload-changed");
        Hash pakHash;
        std::vector<char> buffer(65536);
        for (const auto& entry : entries) {
            Hash sliceHash;
            unsigned int remaining = entry.size;
            while (remaining > 0) {
                auto chunk = (std::streamsize)std::min<unsigned int>(remaining, (unsigned int)buffer.size());
                if (!input.read(buffer.data(), chunk)) throw std::runtime_error("payload-changed");
                pakHash.Add(buffer.data(), (ULONG)chunk);
                sliceHash.Add(buffer.data(), (ULONG)chunk);
                remaining -= (unsigned int)chunk;
            }
            if (sliceHash.Finish() != entry.payloadHash) throw std::runtime_error("payload-changed");
        }
        if (pakHash.Finish() != pakExpected) throw std::runtime_error("payload-changed");
        return;
    }
    for (const auto& entry : entries)
        if (FileHash(root / L"scripts" / entry.file, 32ull * 1024 * 1024) != entry.payloadHash)
            throw std::runtime_error("payload-changed");
}
inline void Status(const fs::path& root, const std::string& text) {
    auto path = root / L"loader-status.txt";
    auto attributes = GetFileAttributesW(path.c_str());
    if (attributes != INVALID_FILE_ATTRIBUTES && !PlainFile(path)) return;
    std::ofstream file(path, std::ios::binary | std::ios::trunc); if (file) file << text;
}
}
