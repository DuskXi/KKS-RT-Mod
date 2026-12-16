// KKS RT Bridge, 2026-11-13: card images (PNG, JPEG) decoded by Windows' own codecs (WIC, Windows Imaging Component) on the
// caller's thread, for managed/Perf/CardTextureDecode.cs. Material Editor decodes every card texture on the main thread
// (ImageConversion.LoadImage, with mips it throws away after one blit): entering the main game's map from a save spent about
// 10.6 s of its white screen there, 1 - 3.6 s a frame while 16 characters loaded. The managed side has them decoded here on
// worker threads, as RGBA8 rows bottom-up (Texture2D.LoadRawTextureData's order), before Material Editor asks for them.
//
// WIC is part of Windows (windowscodecs.lib comes with the Windows SDK): no new library. Thread-safe: each thread joins COM
// once (the multithreaded apartment, or the apartment it already has); one factory for all of them (WIC's factory is
// free-threaded). Never throws, never takes the game down: C++ exceptions and SEH are caught, every failure is a negative
// result, and the managed side then leaves the image to Material Editor's own path.
//
// What is left to Material Editor (a negative result): anything but PNG and JPEG by their content (WebP, BMP, GIF, TIFF...),
// CMYK JPEGs, PNGs with a colour key (tRNS on a grey or RGB image), PNGs cut off or damaged (CheckPng), sides over 16384
// (Unity's largest texture). Checked headless: BridgeTest --image (test/image_cases.py).

#pragma once

#include <objbase.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "windowscodecs.lib")

namespace imagedecode
{
    enum Result
    {
        Ok = 0,
        BadArguments = -1,
        NoCom = -2,
        NoFactory = -3,
        NotAnImage = -4,   // WIC has no decoder for the bytes
        NotPngOrJpeg = -5, // another kind of image
        Unsupported = -6,  // a CMYK JPEG, a PNG with a colour key
        TooLarge = -7,     // a side over MaxSide, or the caller's buffer too small
        DecodeFailed = -8,
        Exception = -9,    // a C++ exception or SEH inside WIC
    };

    constexpr UINT MaxSide = 16384; // Unity's largest texture side

    inline bool IsPng(const uint8_t* d, size_t n)
    {
        static const uint8_t signature[8] = {0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A};
        return n >= 33 && std::memcmp(d, signature, 8) == 0;
    }

    inline bool IsJpeg(const uint8_t* d, size_t n)
    {
        return n >= 4 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF;
    }

    inline uint32_t BigEndian32(const uint8_t* p)
    {
        return (static_cast<uint32_t>(p[0]) << 24) | (static_cast<uint32_t>(p[1]) << 16) | (static_cast<uint32_t>(p[2]) << 8) | p[3];
    }

    // CRC-32 as PNG (and zlib) has it, eight bytes a step
    inline uint32_t Crc32(const uint8_t* p, size_t n)
    {
        static uint32_t table[8][256];
        static std::once_flag once;
        std::call_once(once, [] {
            for (uint32_t i = 0; i < 256; i++)
            {
                uint32_t c = i;
                for (int k = 0; k < 8; k++)
                    c = c & 1 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[0][i] = c;
            }
            for (uint32_t i = 0; i < 256; i++)
                for (int s = 1; s < 8; s++)
                    table[s][i] = (table[s - 1][i] >> 8) ^ table[0][table[s - 1][i] & 0xFF];
        });
        uint32_t crc = 0xFFFFFFFFu;
        for (; n >= 8; n -= 8, p += 8)
        {
            uint32_t one, two;
            std::memcpy(&one, p, 4);
            std::memcpy(&two, p + 4, 4);
            one ^= crc;
            crc = table[7][one & 0xFF] ^ table[6][(one >> 8) & 0xFF] ^ table[5][(one >> 16) & 0xFF] ^ table[4][one >> 24] ^
                  table[3][two & 0xFF] ^ table[2][(two >> 8) & 0xFF] ^ table[1][(two >> 16) & 0xFF] ^ table[0][two >> 24];
        }
        for (; n > 0; n--, p++)
            crc = table[0][(crc ^ *p) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    // a PNG's chunks walked as libpng reads them. WIC decodes a cut-off or damaged PNG without an error (the missing rows left
    // as they were, 2026-11-13 test); libpng, and so Unity's LoadImage, refuses it: such a file is left to Material Editor's
    // own path, whatever that makes of it. Damaged: IHDR not first, a chunk running past the end, no IEND, or (crcs) a wrong
    // CRC on a chunk the pixels come from (IHDR, PLTE, IDAT, tRNS, IEND; libpng only warns about the others). ColourKey: a
    // grey or RGB image (colour type 0 or 2) with a tRNS chunk, one value marked transparent: WIC makes a grey key's pixels
    // black as well as transparent (libpng and PIL keep the grey; an RGB key came out the same), so both are left alone
    enum class Png
    {
        Ok,
        Damaged,
        ColourKey,
    };

    inline Png CheckPng(const uint8_t* d, size_t n, bool crcs)
    {
        if (BigEndian32(d + 8) != 13 || std::memcmp(d + 12, "IHDR", 4) != 0)
            return Png::Damaged;
        const uint8_t colourType = d[25]; // IHDR's data starts at 16: width, height, bit depth, colour type
        bool key = false, data = false;
        for (size_t at = 8; at + 12 <= n;)
        {
            const uint32_t length = BigEndian32(d + at);
            if (length > n - at - 12)
                return Png::Damaged;
            const uint8_t* type = d + at + 4;
            const bool idat = std::memcmp(type, "IDAT", 4) == 0, iend = std::memcmp(type, "IEND", 4) == 0;
            const bool trns = std::memcmp(type, "tRNS", 4) == 0;
            if (crcs && (idat || iend || trns || std::memcmp(type, "IHDR", 4) == 0 || std::memcmp(type, "PLTE", 4) == 0) &&
                Crc32(type, 4 + static_cast<size_t>(length)) != BigEndian32(type + 4 + length))
                return Png::Damaged;
            if (trns && !data && (colourType == 0 || colourType == 2))
                key = true;
            data |= idat;
            if (iend)
                return !data ? Png::Damaged : key ? Png::ColourKey : Png::Ok;
            at += 12 + static_cast<size_t>(length);
        }
        return Png::Damaged; // no IEND: cut off
    }

    // COM on this thread: joined once; a thread already in a single-threaded apartment keeps it
    inline bool JoinCom()
    {
        thread_local int state = 0; // 0 not tried, 1 joined, -1 failed
        if (state == 0)
        {
            const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            state = SUCCEEDED(hr) || hr == RPC_E_CHANGED_MODE ? 1 : -1;
        }
        return state == 1;
    }

    // one factory for every thread, made by the first caller and kept for the life of the process
    inline IWICImagingFactory* Factory()
    {
        static std::once_flag once;
        static IWICImagingFactory* factory = nullptr;
        std::call_once(once, [] {
            if (FAILED(CoCreateInstance(CLSID_WICImagingFactory2, nullptr, CLSCTX_INPROC_SERVER, __uuidof(IWICImagingFactory),
                                        reinterpret_cast<void**>(&factory))))
            {
                factory = nullptr;
                if (FAILED(CoCreateInstance(CLSID_WICImagingFactory1, nullptr, CLSCTX_INPROC_SERVER, __uuidof(IWICImagingFactory),
                                            reinterpret_cast<void**>(&factory))))
                    factory = nullptr;
            }
        });
        return factory;
    }

    // the first frame of a PNG or JPEG in memory, its size checked (crcs: a PNG's CRCs too, CheckPng); the decoder holds the
    // stream, the stream the caller's bytes
    inline int Open(const uint8_t* data, size_t length, bool crcs, IWICImagingFactory*& factory,
                    Microsoft::WRL::ComPtr<IWICBitmapFrameDecode>& frame, UINT& width, UINT& height)
    {
        if (!data || length < 4 || length > 0xFFFFFFFFull)
            return BadArguments;
        const bool png = IsPng(data, length);
        if (!png && !IsJpeg(data, length))
            return NotPngOrJpeg;
        if (png)
        {
            const Png check = CheckPng(data, length, crcs);
            if (check != Png::Ok)
                return check == Png::ColourKey ? Unsupported : DecodeFailed;
        }
        if (!JoinCom())
            return NoCom;
        factory = Factory();
        if (!factory)
            return NoFactory;
        Microsoft::WRL::ComPtr<IWICStream> stream;
        if (FAILED(factory->CreateStream(&stream)) ||
            FAILED(stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(length)))) // read only
            return DecodeFailed;
        Microsoft::WRL::ComPtr<IWICBitmapDecoder> decoder;
        if (FAILED(factory->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnDemand, &decoder)))
            return NotAnImage;
        GUID container = {};
        if (FAILED(decoder->GetContainerFormat(&container)))
            return NotAnImage;
        if (container != GUID_ContainerFormatPng && container != GUID_ContainerFormatJpeg)
            return NotPngOrJpeg;
        if (FAILED(decoder->GetFrame(0, &frame)) || FAILED(frame->GetSize(&width, &height)) || width == 0 || height == 0)
            return DecodeFailed;
        if (width > MaxSide || height > MaxSide)
            return TooLarge;
        WICPixelFormatGUID format = {};
        if (FAILED(frame->GetPixelFormat(&format)))
            return DecodeFailed;
        if (format == GUID_WICPixelFormat32bppCMYK || format == GUID_WICPixelFormat64bppCMYK || format == GUID_WICPixelFormat40bppCMYKAlpha ||
            format == GUID_WICPixelFormat80bppCMYKAlpha)
            return Unsupported;
        return Ok;
    }

    inline int SizeUnguarded(const uint8_t* data, size_t length, int* width, int* height)
    {
        try
        {
            IWICImagingFactory* factory = nullptr;
            Microsoft::WRL::ComPtr<IWICBitmapFrameDecode> frame;
            UINT w = 0, h = 0;
            const int result = Open(data, length, false, factory, frame, w, h);
            if (result != Ok)
                return result;
            if (width)
                *width = static_cast<int>(w);
            if (height)
                *height = static_cast<int>(h);
            return Ok;
        }
        catch (...)
        {
            return Exception;
        }
    }

    // straight (not premultiplied) RGBA8; a 16-bit PNG's channels scaled to 8 bits by WIC's converter
    inline int DecodeUnguarded(const uint8_t* data, size_t length, uint8_t* out, size_t outBytes)
    {
        try
        {
            IWICImagingFactory* factory = nullptr;
            Microsoft::WRL::ComPtr<IWICBitmapFrameDecode> frame;
            UINT w = 0, h = 0;
            const int result = Open(data, length, true, factory, frame, w, h);
            if (result != Ok)
                return result;
            const size_t stride = static_cast<size_t>(w) * 4;
            if (!out || outBytes < stride * h)
                return TooLarge;
            // RGBA where WIC has it (Windows 8 on); BGRA with the red and blue swapped below otherwise
            Microsoft::WRL::ComPtr<IWICFormatConverter> converter;
            bool swap = false;
            if (FAILED(factory->CreateFormatConverter(&converter)))
                return DecodeFailed;
            if (FAILED(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppRGBA, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
            {
                converter.Reset();
                if (FAILED(factory->CreateFormatConverter(&converter)) ||
                    FAILED(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
                    return DecodeFailed;
                swap = true;
            }
            // rows in the file's order (the decoders read forward), each into its place counted from the bottom
            for (UINT y = 0; y < h; y++)
            {
                const WICRect rect = {0, static_cast<INT>(y), static_cast<INT>(w), 1};
                uint8_t* row = out + static_cast<size_t>(h - 1 - y) * stride;
                if (FAILED(converter->CopyPixels(&rect, static_cast<UINT>(stride), static_cast<UINT>(stride), row)))
                    return DecodeFailed;
                if (swap)
                    for (size_t x = 0; x < stride; x += 4)
                    {
                        const uint8_t b = row[x];
                        row[x] = row[x + 2];
                        row[x + 2] = b;
                    }
            }
            return Ok;
        }
        catch (...)
        {
            return Exception;
        }
    }

    inline int Size(const void* data, size_t length, int* width, int* height)
    {
        __try
        {
            return SizeUnguarded(static_cast<const uint8_t*>(data), length, width, height);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return Exception;
        }
    }

    inline int Decode(const void* data, size_t length, void* out, size_t outBytes)
    {
        __try
        {
            return DecodeUnguarded(static_cast<const uint8_t*>(data), length, static_cast<uint8_t*>(out), outBytes);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return Exception;
        }
    }
}
