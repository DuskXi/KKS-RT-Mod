// Writes a scRGB picture (linear Rec.709 primaries, 1.0 = 80 nits, 16-bit float) as a JPEG XR through WIC: what Windows' own
// HDR screenshots are, opened by Photos with its real brightness. And reads one back, for the check that nothing was changed.
//   jxr.exe write <in.raw> <out.jxr>     in.raw: uint32 width, height, then width * height * 4 half floats (RGBA)
//   jxr.exe read  <in.jxr> <out.raw>
#include <windows.h>
#include <wincodec.h>
#include <cstdio>
#include <cstring>
#include <vector>
#pragma comment(lib, "windowscodecs")
#pragma comment(lib, "ole32")
#define CHECK(x) do { HRESULT hr_ = (x); if (FAILED(hr_)) { fprintf(stderr, "%s failed 0x%08lx\n", #x, hr_); return 1; } } while (0)

int wmain(int argc, wchar_t** argv)
{
    if (argc != 4) { fputs("jxr write|read <in> <out>\n", stderr); return 2; }
    CHECK(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
    IWICImagingFactory* factory = nullptr;
    CHECK(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)));
    if (!wcscmp(argv[1], L"write"))
    {
        FILE* f = _wfopen(argv[2], L"rb");
        UINT32 size[2];
        if (!f || fread(size, 4, 2, f) != 2 || !size[0] || !size[1] || size[0] > 16384 || size[1] > 16384) { fputs("bad input\n", stderr); return 1; }
        std::vector<BYTE> pixels(size_t(size[0]) * size[1] * 8);
        if (fread(pixels.data(), 1, pixels.size(), f) != pixels.size()) { fputs("input too short\n", stderr); return 1; }
        fclose(f);
        IWICStream* stream = nullptr;
        CHECK(factory->CreateStream(&stream));
        CHECK(stream->InitializeFromFilename(argv[3], GENERIC_WRITE));
        IWICBitmapEncoder* encoder = nullptr;
        CHECK(factory->CreateEncoder(GUID_ContainerFormatWmp, nullptr, &encoder));
        CHECK(encoder->Initialize(stream, WICBitmapEncoderNoCache));
        IWICBitmapFrameEncode* frame = nullptr;
        IPropertyBag2* options = nullptr;
        CHECK(encoder->CreateNewFrame(&frame, &options));
        PROPBAG2 name = {};
        name.pstrName = const_cast<LPOLESTR>(L"Lossless");
        VARIANT on;
        VariantInit(&on);
        on.vt = VT_BOOL;
        on.boolVal = VARIANT_TRUE;
        CHECK(options->Write(1, &name, &on));
        CHECK(frame->Initialize(options));
        CHECK(frame->SetSize(size[0], size[1]));
        WICPixelFormatGUID format = GUID_WICPixelFormat64bppRGBAHalf;
        CHECK(frame->SetPixelFormat(&format));
        if (format != GUID_WICPixelFormat64bppRGBAHalf) { fputs("the encoder takes no half floats\n", stderr); return 1; }
        CHECK(frame->WritePixels(size[1], size[0] * 8, UINT(pixels.size()), pixels.data()));
        CHECK(frame->Commit());
        CHECK(encoder->Commit());
        return 0;
    }
    IWICBitmapDecoder* decoder = nullptr;
    CHECK(factory->CreateDecoderFromFilename(argv[2], nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder));
    IWICBitmapFrameDecode* frame = nullptr;
    CHECK(decoder->GetFrame(0, &frame));
    IWICBitmapSource* half = nullptr;
    CHECK(WICConvertBitmapSource(GUID_WICPixelFormat64bppRGBAHalf, frame, &half));
    UINT32 size[2];
    CHECK(half->GetSize(&size[0], &size[1]));
    std::vector<BYTE> pixels(size_t(size[0]) * size[1] * 8);
    CHECK(half->CopyPixels(nullptr, size[0] * 8, UINT(pixels.size()), pixels.data()));
    FILE* o = _wfopen(argv[3], L"wb");
    if (!o) return 1;
    fwrite(size, 4, 2, o);
    fwrite(pixels.data(), 1, pixels.size(), o);
    fclose(o);
    return 0;
}
