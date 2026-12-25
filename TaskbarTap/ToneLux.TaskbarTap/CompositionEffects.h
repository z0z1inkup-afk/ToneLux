#pragma once

#include <d2d1_1.h>
#include <d2d1effects.h>
#include <windows.graphics.effects.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Effects.h>
#include <winrt/Windows.UI.h>
#include <vector>

namespace ToneLux::TaskbarTap
{
    namespace Effects = winrt::Windows::Graphics::Effects;
    namespace EffectsAbi = ABI::Windows::Graphics::Effects;

    class EffectBase : public winrt::implements<
        EffectBase,
        Effects::IGraphicsEffect,
        Effects::IGraphicsEffectSource,
        EffectsAbi::IGraphicsEffectD2D1Interop>
    {
    public:
        winrt::hstring Name() const noexcept { return m_name; }
        void Name(winrt::hstring const& value) noexcept { m_name = value; }

        HRESULT STDMETHODCALLTYPE GetNamedPropertyMapping(
            LPCWSTR name,
            UINT* index,
            EffectsAbi::GRAPHICS_EFFECT_PROPERTY_MAPPING* mapping) override
        {
            if (!index || !mapping || !name) return E_INVALIDARG;
            *index = 0;
            *mapping = EffectsAbi::GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT;
            return E_NOTIMPL;
        }

        HRESULT STDMETHODCALLTYPE GetSource(
            UINT index,
            EffectsAbi::IGraphicsEffectSource** source) override
        {
            if (!source) return E_POINTER;
            *source = nullptr;
            if (index >= m_sources.size() || !m_sources[index]) return E_BOUNDS;
            auto abiSource = m_sources[index].as<EffectsAbi::IGraphicsEffectSource>();
            abiSource.copy_to(source);
            return *source ? S_OK : E_NOINTERFACE;
        }

        HRESULT STDMETHODCALLTYPE GetSourceCount(UINT* count) override
        {
            if (!count) return E_POINTER;
            *count = static_cast<UINT>(m_sources.size());
            return S_OK;
        }

    protected:
        static HRESULT CopyPropertyValue(
            winrt::Windows::Foundation::IInspectable const& box,
            ABI::Windows::Foundation::IPropertyValue** outVal) noexcept
        {
            if (!outVal) return E_POINTER;
            *outVal = nullptr;
            if (!box) return E_FAIL;
            try
            {
                auto pv = box.as<ABI::Windows::Foundation::IPropertyValue>();
                pv.copy_to(outVal);
                return S_OK;
            }
            catch (...)
            {
                return E_FAIL;
            }
        }

        winrt::hstring m_name;
        std::vector<Effects::IGraphicsEffectSource> m_sources;
    };

    class ColorSourceEffect : public EffectBase
    {
    public:
        void Color(winrt::Windows::UI::Color const& c) noexcept { m_color = c; }

        HRESULT STDMETHODCALLTYPE GetEffectId(GUID* id) override
        {
            if (!id) return E_POINTER;
            *id = CLSID_D2D1Flood;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetPropertyCount(UINT* count) override
        {
            if (!count) return E_POINTER;
            *count = 1;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetProperty(
            UINT index,
            ABI::Windows::Foundation::IPropertyValue** value) override
        {
            if (index != 0) return E_BOUNDS;
            float rgba[4] = {
                m_color.R / 255.0f,
                m_color.G / 255.0f,
                m_color.B / 255.0f,
                m_color.A / 255.0f
            };
            auto box = winrt::Windows::Foundation::PropertyValue::CreateSingleArray(rgba);
            return CopyPropertyValue(box, value);
        }

    private:
        winrt::Windows::UI::Color m_color{ 0, 0, 0, 0 };
    };

    class GaussianBlurEffect : public EffectBase
    {
    public:
        void Source(Effects::IGraphicsEffectSource const& src)
        {
            m_sources.clear();
            m_sources.push_back(src);
        }

        void BlurAmount(float amount) noexcept { m_blurAmount = amount; }

        HRESULT STDMETHODCALLTYPE GetEffectId(GUID* id) override
        {
            if (!id) return E_POINTER;
            *id = CLSID_D2D1GaussianBlur;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetPropertyCount(UINT* count) override
        {
            if (!count) return E_POINTER;
            *count = 3;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetProperty(
            UINT index,
            ABI::Windows::Foundation::IPropertyValue** value) override
        {
            switch (index)
            {
            case D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION:
                return CopyPropertyValue(winrt::Windows::Foundation::PropertyValue::CreateSingle(m_blurAmount), value);
            case D2D1_GAUSSIANBLUR_PROP_OPTIMIZATION:
                return CopyPropertyValue(winrt::Windows::Foundation::PropertyValue::CreateUInt32(D2D1_GAUSSIANBLUR_OPTIMIZATION_BALANCED), value);
            case D2D1_GAUSSIANBLUR_PROP_BORDER_MODE:
                return CopyPropertyValue(winrt::Windows::Foundation::PropertyValue::CreateUInt32(D2D1_BORDER_MODE_HARD), value);
            default:
                return E_BOUNDS;
            }
        }

    private:
        float m_blurAmount = 12.0f;
    };

    class CompositeEffect : public EffectBase
    {
    public:
        void Mode(D2D1_COMPOSITE_MODE mode) noexcept { m_mode = mode; }

        void AddSource(Effects::IGraphicsEffectSource const& src)
        {
            m_sources.push_back(src);
        }

        HRESULT STDMETHODCALLTYPE GetEffectId(GUID* id) override
        {
            if (!id) return E_POINTER;
            *id = CLSID_D2D1Composite;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetPropertyCount(UINT* count) override
        {
            if (!count) return E_POINTER;
            *count = 1;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetProperty(
            UINT index,
            ABI::Windows::Foundation::IPropertyValue** value) override
        {
            if (index != 0) return E_BOUNDS;
            return CopyPropertyValue(
                winrt::Windows::Foundation::PropertyValue::CreateUInt32(static_cast<uint32_t>(m_mode)),
                value);
        }

    private:
        D2D1_COMPOSITE_MODE m_mode = D2D1_COMPOSITE_MODE_SOURCE_OVER;
    };
}
