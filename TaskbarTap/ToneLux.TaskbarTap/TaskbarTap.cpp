#include "TaskbarTapProtocol.h"
#ifdef GetCurrentTime
#undef GetCurrentTime
#endif
#include "CompositionEffects.h"

#include <ocidl.h>
#include <xamlom.h>
#include <windows.ui.xaml.hosting.desktopwindowxamlsource.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Composition.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>

#include <atomic>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

namespace winrt_xaml = winrt::Windows::UI::Xaml;
namespace winrt_controls = winrt::Windows::UI::Xaml::Controls;
namespace winrt_media = winrt::Windows::UI::Xaml::Media;
namespace winrt_shapes = winrt::Windows::UI::Xaml::Shapes;
namespace winrt_hosting = winrt::Windows::UI::Xaml::Hosting;
namespace winrt_comp = winrt::Windows::UI::Composition;
namespace winrt_ui = winrt::Windows::UI;

namespace
{
    using namespace ToneLux::TaskbarTap;

    std::atomic<LONG> g_moduleRefCount{ 0 };

    struct NodeRecord
    {
        InstanceHandle parent = 0;
        std::wstring type;
        std::wstring name;
    };

    struct PendingCandidate
    {
        std::wstring type;
        std::wstring name;
    };

    struct StyleState
    {
        AppearanceMode mode = AppearanceMode::Normal;
        uint8_t a = 0;
        uint8_t r = 0;
        uint8_t g = 0;
        uint8_t b = 0;
        bool border = true;
        int blurRadius = 12;
    };

    struct StrokeTarget
    {
        InstanceHandle handle = 0;
        std::wstring name;
        winrt::weak_ref<winrt_xaml::FrameworkElement> element;

        bool hasOriginalFill = false;
        winrt_media::Brush originalFillBrush{ nullptr };
        bool hasOriginalShapeStroke = false;
        winrt_media::Brush originalShapeStrokeBrush{ nullptr };
        bool hasOriginalVisualState = false;
        winrt_xaml::Visibility originalVisibility = winrt_xaml::Visibility::Visible;
        double originalOpacity = 1.0;

        winrt_media::Brush appliedBrush{ nullptr };
        int64_t fillCallbackToken = 0;
        int64_t strokePropCallbackToken = 0;
        int64_t visibilityCallbackToken = 0;
        int64_t opacityCallbackToken = 0;
        bool isSetting = false;
        bool isHidden = false;
    };

    struct TaskbarTarget
    {
        HWND hwnd = nullptr;
        InstanceHandle fillHandle = 0;

        winrt::weak_ref<winrt_xaml::FrameworkElement> fillElement;
        std::vector<std::shared_ptr<StrokeTarget>> strokes;
        winrt::Windows::UI::Core::CoreDispatcher dispatcher{ nullptr };

        // Saved original state for clean restore
        bool hasOriginalFill = false;
        winrt_media::Brush originalFillBrush{ nullptr };
        bool hasOriginalFillShapeStroke = false;
        winrt_media::Brush originalFillShapeStrokeBrush{ nullptr };
        winrt_media::Brush appliedFillBrush{ nullptr };
        int64_t fillCallbackToken = 0;
        bool fillCallbackIsShape = false;
        bool isSettingFillBrush = false;
        bool hasAppliedFill = false;

        // Custom composition visual attached as child of BackgroundFill (Blur mode only)
        winrt_comp::SpriteVisual customVisual{ nullptr };
        winrt_comp::ExpressionAnimation sizeAnimation{ nullptr };

        StyleState activeStyle{};
    };

    class TaskbarTapSite final : public IObjectWithSite, public IVisualTreeServiceCallback2
    {
    public:
        TaskbarTapSite()
        {
            g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
            TapLog("TAP", "TaskbarTapSite created");
        }

        ~TaskbarTapSite()
        {
            ShutdownInternal();
            g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
            TapLog("TAP", "TaskbarTapSite destroyed");
        }

        // IUnknown
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;

            if (riid == __uuidof(IUnknown) || riid == __uuidof(IObjectWithSite))
            {
                *ppvObject = static_cast<IObjectWithSite*>(this);
            }
            else if (riid == __uuidof(IVisualTreeServiceCallback) || riid == __uuidof(IVisualTreeServiceCallback2))
            {
                *ppvObject = static_cast<IVisualTreeServiceCallback2*>(this);
            }
            else
            {
                return E_NOINTERFACE;
            }

            AddRef();
            return S_OK;
        }

        ULONG STDMETHODCALLTYPE AddRef() override
        {
            return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
        }

        ULONG STDMETHODCALLTYPE Release() override
        {
            ULONG remaining = static_cast<ULONG>(m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1);
            if (remaining == 0)
            {
                delete this;
            }
            return remaining;
        }

        // IObjectWithSite
        HRESULT STDMETHODCALLTYPE SetSite(IUnknown* pUnkSite) override
        {
            if (!pUnkSite)
            {
                TapLog("TAP", "SetSite(nullptr) -> shutting down");
                ShutdownInternal();
                return S_OK;
            }

            TapLog("TAP", "SetSite(non-null) -> initializing");
            ShutdownInternal();

            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_site.copy_from(pUnkSite);
                m_xamlDiag = m_site.try_as<IXamlDiagnostics>();
                m_treeService = m_site.try_as<IVisualTreeService3>();
                m_running.store(true, std::memory_order_release);
            }

            if (!m_treeService)
            {
                TapLog("TAP", "ERROR: Failed to QI IVisualTreeService3");
                return E_NOINTERFACE;
            }

            // 先启动管道线程，让 TaskbarHost 在数毫秒内完成握手，再遍历整棵 XAML 树。
            m_pipeThread = std::thread([this]() { BridgePipeLoop(); });

            HRESULT hr = m_treeService->AdviseVisualTreeChange(this);
            TapLog("TAP", "AdviseVisualTreeChange hr=0x%08lX (xamlDiag=%d)",
                static_cast<unsigned long>(hr), m_xamlDiag ? 1 : 0);
            if (FAILED(hr))
            {
                ShutdownInternal();
            }
            return hr;
        }

        HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** ppvSite) override
        {
            if (!ppvSite) return E_POINTER;
            *ppvSite = nullptr;
            std::lock_guard<std::mutex> lock(m_mutex);
            if (!m_site) return E_FAIL;
            return m_site->QueryInterface(riid, ppvSite);
        }

        // IVisualTreeServiceCallback
        HRESULT STDMETHODCALLTYPE OnVisualTreeChange(
            ParentChildRelation relation,
            VisualElement element,
            VisualMutationType mutationType) override
        {
            try
            {
                if (mutationType == Add)
                {
                    std::wstring elemType = element.Type ? element.Type : L"";
                    std::wstring elemName = element.Name ? element.Name : L"";

                    {
                        std::lock_guard<std::mutex> lock(m_mutex);
                        m_nodes[element.Handle] = NodeRecord{ relation.Parent, elemType, elemName };
                    }

                    if (elemType.find(L"TaskbarFrame") != std::wstring::npos ||
                        elemName == L"BackgroundFill" ||
                        elemName == L"BackgroundStroke" ||
                        elemName == L"ScreenEdgeStroke")
                    {
                        std::string typeUtf8 = WideToUtf8(elemType);
                        std::string nameUtf8 = WideToUtf8(elemName);
                        TapLog("TAP", "VisualTree ADD handle=0x%llX parent=0x%llX type='%s' name='%s'",
                            static_cast<unsigned long long>(element.Handle),
                            static_cast<unsigned long long>(relation.Parent),
                            typeUtf8.c_str(),
                            nameUtf8.c_str());
                    }

                    bool isNamedStroke = (elemName == L"BackgroundStroke" || elemName == L"ScreenEdgeStroke");
                    bool endsWithStroke = (elemName.size() >= 6 &&
                        elemName.compare(elemName.size() - 6, 6, L"Stroke") == 0);
                    bool isCandidate = (elemName == L"BackgroundFill" || isNamedStroke || endsWithStroke);

                    if (isCandidate)
                    {
                        if (IsUnderTaskbarFrame(element.Handle))
                        {
                            HandleTaskbarVisualAdded(element.Handle, elemType, elemName);
                        }
                        else
                        {
                            // 子树可能自底向上挂载，先缓存候选节点等待父链补齐后重查。
                            std::lock_guard<std::mutex> lock(m_mutex);
                            m_pendingCandidates[element.Handle] = PendingCandidate{ elemType, elemName };
                        }
                    }
                    else
                    {
                        std::vector<std::pair<InstanceHandle, PendingCandidate>> readyCandidates;
                        {
                            std::lock_guard<std::mutex> lock(m_mutex);
                            if (!m_pendingCandidates.empty())
                            {
                                for (auto it = m_pendingCandidates.begin(); it != m_pendingCandidates.end(); )
                                {
                                    if (IsUnderTaskbarFrameLocked(it->first))
                                    {
                                        readyCandidates.emplace_back(it->first, std::move(it->second));
                                        it = m_pendingCandidates.erase(it);
                                    }
                                    else
                                    {
                                        ++it;
                                    }
                                }
                            }
                        }

                        for (auto const& cand : readyCandidates)
                        {
                            HandleTaskbarVisualAdded(cand.first, cand.second.type, cand.second.name);
                        }

                        if ((elemType.find(L"TaskbarBackground") != std::wstring::npos ||
                             elemType.find(L"TaskbarFrame") != std::wstring::npos ||
                             elemName == L"RootGrid") &&
                            IsUnderTaskbarFrame(element.Handle))
                        {
                            LogContainerBorderIfAny(element.Handle, elemType, elemName);
                        }
                    }
                }
                else if (mutationType == Remove)
                {
                    HandleElementRemoved(element.Handle);
                }
            }
            catch (...)
            {
                // Never throw across COM boundary into explorer.exe
            }

            return S_OK;
        }

        // IVisualTreeServiceCallback2
        HRESULT STDMETHODCALLTYPE OnElementStateChanged(
            InstanceHandle /*element*/,
            VisualElementState /*elementState*/,
            LPCWSTR /*context*/) override
        {
            return S_OK;
        }

    private:
        static std::string WideToUtf8(const std::wstring& ws)
        {
            if (ws.empty()) return "";
            int len = WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), nullptr, 0, nullptr, nullptr);
            if (len <= 0) return "";
            std::string out(len, '\0');
            WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), out.data(), len, nullptr, nullptr);
            return out;
        }

        void UnadviseAndClearSite()
        {
            winrt::com_ptr<IVisualTreeService3> treeService;
            winrt::Windows::UI::Core::CoreDispatcher disp{ nullptr };
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                for (auto const& kv : m_targets)
                {
                    if (kv.second && kv.second->dispatcher)
                    {
                        disp = kv.second->dispatcher;
                        break;
                    }
                }
                treeService = m_treeService;
                m_treeService = nullptr;
                m_xamlDiag = nullptr;
                m_site = nullptr;
                m_nodes.clear();
                m_pendingCandidates.clear();
                m_targets.clear();
                m_pendingStyles.clear();
                m_pendingGlobalStyle.reset();
            }

            if (treeService)
            {
                try
                {
                    if (!disp || disp.HasThreadAccess())
                    {
                        treeService->UnadviseVisualTreeChange(this);
                    }
                    else
                    {
                        HANDLE rawEvt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                        if (!rawEvt)
                        {
                            treeService->UnadviseVisualTreeChange(this);
                        }
                        else
                        {
                            std::shared_ptr<void> doneEvent(rawEvt, [](void* h) {
                                if (h) CloseHandle(static_cast<HANDLE>(h));
                            });
                            AddRef();
                            bool queued = false;
                            try
                            {
                                auto asyncOp = disp.RunAsync(
                                    winrt::Windows::UI::Core::CoreDispatcherPriority::High,
                                    [this, treeService, doneEvent]() {
                                        try
                                        {
                                            treeService->UnadviseVisualTreeChange(this);
                                        }
                                        catch (...)
                                        {
                                        }
                                        SetEvent(static_cast<HANDLE>(doneEvent.get()));
                                        this->Release();
                                    });
                                (void)asyncOp;
                                queued = true;
                            }
                            catch (...)
                            {
                                Release();
                            }

                            if (queued)
                            {
                                WaitForSingleObject(static_cast<HANDLE>(doneEvent.get()), 500);
                            }
                            else
                            {
                                treeService->UnadviseVisualTreeChange(this);
                            }
                        }
                    }
                }
                catch (...)
                {
                }
            }
        }

        void ShutdownInternal()
        {
            bool wasRunning = m_running.exchange(false, std::memory_order_acq_rel);

            if (wasRunning)
            {
                RestoreAllTargets(true);
            }

            {
                std::lock_guard<std::mutex> lock(m_mutex);
                if (m_pipeHandle != INVALID_HANDLE_VALUE)
                {
                    CancelIoEx(m_pipeHandle, nullptr);
                    CloseHandle(m_pipeHandle);
                    m_pipeHandle = INVALID_HANDLE_VALUE;
                }
            }

            if (m_pipeThread.joinable())
            {
                if (std::this_thread::get_id() != m_pipeThread.get_id())
                {
                    m_pipeThread.join();
                }
                else
                {
                    m_pipeThread.detach();
                }
            }

            UnadviseAndClearSite();
        }

        bool IsUnderTaskbarFrameLocked(InstanceHandle handle)
        {
            InstanceHandle cur = handle;
            for (int depth = 0; depth < 32 && cur != 0; ++depth)
            {
                auto it = m_nodes.find(cur);
                if (it == m_nodes.end()) break;
                if (it->second.type.find(L"TaskbarFrame") != std::wstring::npos)
                {
                    return true;
                }
                cur = it->second.parent;
            }
            return false;
        }

        bool IsUnderTaskbarFrame(InstanceHandle handle)
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            return IsUnderTaskbarFrameLocked(handle);
        }

        HWND ResolveTaskbarHwnd(InstanceHandle handle, winrt_xaml::FrameworkElement const& fe)
        {
            // Strategy 1: walk parent chain via IXamlDiagnostics looking for IDesktopWindowXamlSourceNative
            winrt::com_ptr<IXamlDiagnostics> diag;
            std::vector<InstanceHandle> chain;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                diag = m_xamlDiag;
                InstanceHandle cur = handle;
                for (int depth = 0; depth < 48 && cur != 0; ++depth)
                {
                    chain.push_back(cur);
                    auto it = m_nodes.find(cur);
                    if (it == m_nodes.end()) break;
                    cur = it->second.parent;
                }
            }

            if (diag)
            {
                for (InstanceHandle nodeHandle : chain)
                {
                    IInspectable* rawInsp = nullptr;
                    if (SUCCEEDED(diag->GetIInspectableFromHandle(nodeHandle, &rawInsp)) && rawInsp)
                    {
                        winrt::com_ptr<IInspectable> insp;
                        insp.attach(rawInsp);
                        if (auto native = insp.try_as<IDesktopWindowXamlSourceNative>())
                        {
                            HWND bridgeHwnd = nullptr;
                            if (SUCCEEDED(native->get_WindowHandle(&bridgeHwnd)) && bridgeHwnd)
                            {
                                HWND rootHwnd = GetAncestor(bridgeHwnd, GA_ROOT);
                                if (!rootHwnd) rootHwnd = bridgeHwnd;

                                wchar_t clsName[128] = {};
                                int clsLen = GetClassNameW(rootHwnd, clsName, static_cast<int>(std::size(clsName)));
                                bool isTaskbarWindow = (clsLen > 0) &&
                                    (wcscmp(clsName, L"Shell_TrayWnd") == 0 ||
                                     wcscmp(clsName, L"Shell_SecondaryTrayWnd") == 0);
                                if (!isTaskbarWindow)
                                {
                                    TapLog("TAP", "Ignoring non-taskbar root HWND=0x%llX class='%s'",
                                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(rootHwnd)),
                                        WideToUtf8(std::wstring(clsName, clsLen > 0 ? clsLen : 0)).c_str());
                                    return nullptr;
                                }

                                TapLog("TAP", "Resolved HWND via IDesktopWindowXamlSourceNative: bridge=0x%llX root=0x%llX",
                                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(bridgeHwnd)),
                                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(rootHwnd)));
                                return rootHwnd;
                            }
                        }
                    }
                }
            }

            // Strategy 2: fallback via element's XamlRoot / primary taskbar HWND
            try
            {
                if (fe)
                {
                    HWND primary = FindWindowW(L"Shell_TrayWnd", nullptr);
                    HWND secondary = FindWindowExW(nullptr, nullptr, L"Shell_SecondaryTrayWnd", nullptr);
                    if (!secondary && primary)
                    {
                        TapLog("TAP", "Resolved HWND via single-monitor Shell_TrayWnd fallback: 0x%llX",
                            static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(primary)));
                        return primary;
                    }
                }
            }
            catch (...)
            {
            }

            HWND fallback = FindWindowW(L"Shell_TrayWnd", nullptr);
            TapLog("TAP", "Resolved HWND via default Shell_TrayWnd fallback: 0x%llX",
                static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(fallback)));
            return fallback;
        }

        void LogContainerBorderIfAny(InstanceHandle handle, const std::wstring& elemType, const std::wstring& elemName)
        {
            try
            {
                winrt::com_ptr<IXamlDiagnostics> diag;
                {
                    std::lock_guard<std::mutex> lock(m_mutex);
                    diag = m_xamlDiag;
                }
                if (!diag) return;

                IInspectable* rawInsp = nullptr;
                if (FAILED(diag->GetIInspectableFromHandle(handle, &rawInsp)) || !rawInsp) return;

                winrt::com_ptr<IInspectable> insp;
                insp.attach(rawInsp);

                double topThickness = 0.0;
                if (auto ctrl = insp.try_as<winrt_controls::Control>())
                {
                    topThickness = ctrl.BorderThickness().Top;
                }
                else if (auto bdr = insp.try_as<winrt_controls::Border>())
                {
                    topThickness = bdr.BorderThickness().Top;
                }
                else if (auto grid = insp.try_as<winrt_controls::Grid>())
                {
                    topThickness = grid.BorderThickness().Top;
                }

                if (topThickness > 0.0)
                {
                    TapLog("TAP", "DIAG ContainerBorderTop type='%s' name='%s' handle=0x%llX top=%.2f",
                        WideToUtf8(elemType).c_str(),
                        WideToUtf8(elemName).c_str(),
                        static_cast<unsigned long long>(handle),
                        topThickness);
                }
            }
            catch (...)
            {
            }
        }

        void HandleTaskbarVisualAdded(InstanceHandle handle, const std::wstring& elemType, const std::wstring& elemName)
        {
            if (!IsUnderTaskbarFrame(handle))
            {
                // Still inspect BackgroundFill/BackgroundStroke if it wasn't under a node whose type contains "TaskbarFrame"
                // Log skipped ones once in case Win11 26H2 renamed TaskbarFrame.
                TapLog("TAP", "Skipping %s handle=0x%llX (not under TaskbarFrame)",
                    WideToUtf8(elemName).c_str(),
                    static_cast<unsigned long long>(handle));
                return;
            }

            winrt::com_ptr<IXamlDiagnostics> diag;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                diag = m_xamlDiag;
            }
            if (!diag) return;

            IInspectable* rawInsp = nullptr;
            if (FAILED(diag->GetIInspectableFromHandle(handle, &rawInsp)) || !rawInsp)
            {
                TapLog("TAP", "GetIInspectableFromHandle failed for %s handle=0x%llX",
                    WideToUtf8(elemName).c_str(),
                    static_cast<unsigned long long>(handle));
                return;
            }

            winrt::com_ptr<IInspectable> insp;
            insp.attach(rawInsp);

            winrt_xaml::FrameworkElement fe{ nullptr };
            if (FAILED(insp->QueryInterface(winrt::guid_of<winrt_xaml::FrameworkElement>(), winrt::put_abi(fe))) || !fe)
            {
                TapLog("TAP", "Element %s handle=0x%llX is not FrameworkElement",
                    WideToUtf8(elemName).c_str(),
                    static_cast<unsigned long long>(handle));
                return;
            }

            HWND hwnd = ResolveTaskbarHwnd(handle, fe);
            if (!hwnd)
            {
                return;
            }

            std::shared_ptr<TaskbarTarget> target;
            std::optional<StyleState> pendingStyle;

            {
                std::lock_guard<std::mutex> lock(m_mutex);
                auto& ptr = m_targets[hwnd];
                if (!ptr)
                {
                    ptr = std::make_shared<TaskbarTarget>();
                    ptr->hwnd = hwnd;
                }
                target = ptr;

                try
                {
                    target->dispatcher = fe.Dispatcher();
                }
                catch (...)
                {
                }

                if (elemName == L"BackgroundFill")
                {
                    target->fillHandle = handle;
                    target->fillElement = winrt::make_weak(fe);
                    TapLog("TAP", "Registered BackgroundFill for hwnd=0x%llX handle=0x%llX",
                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)),
                        static_cast<unsigned long long>(handle));
                }
                else
                {
                    bool exists = false;
                    for (auto const& st : target->strokes)
                    {
                        if (st->handle == handle)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        auto st = std::make_shared<StrokeTarget>();
                        st->handle = handle;
                        st->name = elemName;
                        st->element = winrt::make_weak(fe);
                        target->strokes.push_back(st);

                        double w = 0.0, h = 0.0, op = 1.0;
                        int vis = -1, hasFill = 0, hasStroke = 0;
                        try
                        {
                            w = fe.ActualWidth();
                            h = fe.ActualHeight();
                            op = fe.Opacity();
                            vis = static_cast<int>(fe.Visibility());
                            winrt_media::Brush b{ nullptr };
                            bool isShape = false;
                            if (TryGetElementBrush(fe, b, isShape) && b) hasFill = 1;
                            if (auto sh = fe.try_as<winrt_shapes::Shape>())
                            {
                                if (sh.Stroke()) hasStroke = 1;
                            }
                        }
                        catch (...)
                        {
                        }

                        TapLog("TAP", "Registered Stroke '%s' type='%s' hwnd=0x%llX handle=0x%llX size=%.1fx%.1f vis=%d op=%.2f hasFill=%d hasStroke=%d",
                            WideToUtf8(elemName).c_str(),
                            WideToUtf8(elemType).c_str(),
                            static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)),
                            static_cast<unsigned long long>(handle),
                            w, h, vis, op, hasFill, hasStroke);
                    }
                }

                auto pIt = m_pendingStyles.find(hwnd);
                if (pIt != m_pendingStyles.end())
                {
                    pendingStyle = pIt->second;
                }
                else if (m_pendingGlobalStyle.has_value())
                {
                    pendingStyle = m_pendingGlobalStyle;
                }
            }

            if (pendingStyle.has_value())
            {
                ApplyStyleOnDispatcher(target, *pendingStyle);
            }
        }

        void HandleElementRemoved(InstanceHandle handle)
        {
            std::shared_ptr<TaskbarTarget> toRestore;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_nodes.erase(handle);
                m_pendingCandidates.erase(handle);
                for (auto it = m_targets.begin(); it != m_targets.end(); )
                {
                    auto& t = it->second;
                    if (t->fillHandle == handle)
                    {
                        t->fillHandle = 0;
                        t->fillElement = {};
                        t->customVisual = nullptr;
                        t->sizeAnimation = nullptr;
                        t->fillCallbackToken = 0;
                        t->hasOriginalFill = false;
                        t->originalFillBrush = nullptr;
                        t->hasOriginalFillShapeStroke = false;
                        t->originalFillShapeStrokeBrush = nullptr;
                        t->appliedFillBrush = nullptr;
                        t->hasAppliedFill = false;
                        t->isSettingFillBrush = false;
                    }
                    for (auto sIt = t->strokes.begin(); sIt != t->strokes.end(); )
                    {
                        if ((*sIt)->handle == handle)
                        {
                            sIt = t->strokes.erase(sIt);
                        }
                        else
                        {
                            ++sIt;
                        }
                    }

                    if (t->fillHandle == 0 && t->strokes.empty())
                    {
                        it = m_targets.erase(it);
                    }
                    else
                    {
                        ++it;
                    }
                }
            }
        }

        static bool TryGetElementBrush(winrt_xaml::FrameworkElement const& fe, winrt_media::Brush& outBrush, bool& outIsShape)
        {
            outBrush = nullptr;
            outIsShape = false;
            if (auto shape = fe.try_as<winrt_shapes::Shape>())
            {
                outBrush = shape.Fill();
                outIsShape = true;
                return true;
            }
            if (auto border = fe.try_as<winrt_controls::Border>())
            {
                outBrush = border.Background();
                outIsShape = false;
                return true;
            }
            if (auto panel = fe.try_as<winrt_controls::Panel>())
            {
                outBrush = panel.Background();
                outIsShape = false;
                return true;
            }
            return false;
        }

        static bool TrySetElementBrush(winrt_xaml::FrameworkElement const& fe, winrt_media::Brush const& brush)
        {
            if (auto shape = fe.try_as<winrt_shapes::Shape>())
            {
                shape.Fill(brush);
                return true;
            }
            if (auto border = fe.try_as<winrt_controls::Border>())
            {
                border.Background(brush);
                return true;
            }
            if (auto panel = fe.try_as<winrt_controls::Panel>())
            {
                panel.Background(brush);
                return true;
            }
            return false;
        }

        static winrt_xaml::DependencyProperty GetBrushProperty(winrt_xaml::FrameworkElement const& fe, bool& outIsShape)
        {
            if (fe.try_as<winrt_shapes::Shape>())
            {
                outIsShape = true;
                return winrt_shapes::Shape::FillProperty();
            }
            if (fe.try_as<winrt_controls::Border>())
            {
                outIsShape = false;
                return winrt_controls::Border::BackgroundProperty();
            }
            if (fe.try_as<winrt_controls::Panel>())
            {
                outIsShape = false;
                return winrt_controls::Panel::BackgroundProperty();
            }
            outIsShape = false;
            return nullptr;
        }

        void UnregisterFillGuard(std::shared_ptr<TaskbarTarget> const& target, winrt_xaml::FrameworkElement const& fillFe)
        {
            if (target->fillCallbackToken == 0 || !fillFe) return;
            try
            {
                bool unused = false;
                auto prop = GetBrushProperty(fillFe, unused);
                if (prop)
                {
                    fillFe.UnregisterPropertyChangedCallback(prop, target->fillCallbackToken);
                }
            }
            catch (...)
            {
            }
            target->fillCallbackToken = 0;
        }

        void EnsureFillGuard(std::shared_ptr<TaskbarTarget> const& target, winrt_xaml::FrameworkElement const& fillFe)
        {
            if (target->fillCallbackToken != 0 || !fillFe) return;

            bool isShape = false;
            auto prop = GetBrushProperty(fillFe, isShape);
            if (!prop) return;

            target->fillCallbackIsShape = isShape;
            std::weak_ptr<TaskbarTarget> weakTarget = target;
            target->fillCallbackToken = fillFe.RegisterPropertyChangedCallback(
                prop,
                [weakTarget](winrt_xaml::DependencyObject const& sender, winrt_xaml::DependencyProperty const& /*dp*/) {
                    auto t = weakTarget.lock();
                    if (!t || t->isSettingFillBrush || !t->hasAppliedFill || !t->appliedFillBrush) return;
                    try
                    {
                        if (auto fe = sender.try_as<winrt_xaml::FrameworkElement>())
                        {
                            winrt_media::Brush current{ nullptr };
                            bool unused = false;
                            if (TryGetElementBrush(fe, current, unused) && current != t->appliedFillBrush)
                            {
                                if (current)
                                {
                                    t->originalFillBrush = current;
                                    t->hasOriginalFill = true;
                                }
                                t->isSettingFillBrush = true;
                                TrySetElementBrush(fe, t->appliedFillBrush);
                                t->isSettingFillBrush = false;
                            }
                        }
                    }
                    catch (...)
                    {
                        t->isSettingFillBrush = false;
                    }
                });
        }

        void UnregisterStrokeGuards(std::shared_ptr<StrokeTarget> const& st, winrt_xaml::FrameworkElement const& fe)
        {
            if (!fe)
            {
                st->fillCallbackToken = 0;
                st->strokePropCallbackToken = 0;
                st->visibilityCallbackToken = 0;
                st->opacityCallbackToken = 0;
                return;
            }
            try
            {
                if (st->fillCallbackToken != 0)
                {
                    bool unused = false;
                    auto prop = GetBrushProperty(fe, unused);
                    if (prop) fe.UnregisterPropertyChangedCallback(prop, st->fillCallbackToken);
                }
                if (st->strokePropCallbackToken != 0)
                {
                    fe.UnregisterPropertyChangedCallback(winrt_shapes::Shape::StrokeProperty(), st->strokePropCallbackToken);
                }
                if (st->visibilityCallbackToken != 0)
                {
                    fe.UnregisterPropertyChangedCallback(winrt_xaml::UIElement::VisibilityProperty(), st->visibilityCallbackToken);
                }
                if (st->opacityCallbackToken != 0)
                {
                    fe.UnregisterPropertyChangedCallback(winrt_xaml::UIElement::OpacityProperty(), st->opacityCallbackToken);
                }
            }
            catch (...)
            {
            }
            st->fillCallbackToken = 0;
            st->strokePropCallbackToken = 0;
            st->visibilityCallbackToken = 0;
            st->opacityCallbackToken = 0;
        }

        void EnsureStrokeGuards(std::shared_ptr<StrokeTarget> const& st, winrt_xaml::FrameworkElement const& fe)
        {
            if (!fe) return;
            std::weak_ptr<StrokeTarget> weakSt = st;

            if (st->fillCallbackToken == 0)
            {
                bool unused = false;
                auto prop = GetBrushProperty(fe, unused);
                if (prop)
                {
                    st->fillCallbackToken = fe.RegisterPropertyChangedCallback(
                        prop,
                        [weakSt](winrt_xaml::DependencyObject const& sender, winrt_xaml::DependencyProperty const& /*dp*/) {
                            auto s = weakSt.lock();
                            if (!s || s->isSetting || !s->isHidden || !s->appliedBrush) return;
                            try
                            {
                                if (auto elem = sender.try_as<winrt_xaml::FrameworkElement>())
                                {
                                    winrt_media::Brush current{ nullptr };
                                    bool shapeFlag = false;
                                    if (TryGetElementBrush(elem, current, shapeFlag) && current != s->appliedBrush)
                                    {
                                        if (current)
                                        {
                                            s->originalFillBrush = current;
                                            s->hasOriginalFill = true;
                                        }
                                        s->isSetting = true;
                                        TrySetElementBrush(elem, s->appliedBrush);
                                        s->isSetting = false;
                                    }
                                }
                            }
                            catch (...)
                            {
                                s->isSetting = false;
                            }
                        });
                }
            }

            if (st->strokePropCallbackToken == 0 && fe.try_as<winrt_shapes::Shape>())
            {
                st->strokePropCallbackToken = fe.RegisterPropertyChangedCallback(
                    winrt_shapes::Shape::StrokeProperty(),
                    [weakSt](winrt_xaml::DependencyObject const& sender, winrt_xaml::DependencyProperty const& /*dp*/) {
                        auto s = weakSt.lock();
                        if (!s || s->isSetting || !s->isHidden || !s->appliedBrush) return;
                        try
                        {
                            if (auto sh = sender.try_as<winrt_shapes::Shape>())
                            {
                                auto current = sh.Stroke();
                                if (current != s->appliedBrush)
                                {
                                    if (current)
                                    {
                                        s->originalShapeStrokeBrush = current;
                                        s->hasOriginalShapeStroke = true;
                                    }
                                    s->isSetting = true;
                                    sh.Stroke(s->appliedBrush);
                                    s->isSetting = false;
                                }
                            }
                        }
                        catch (...)
                        {
                            s->isSetting = false;
                        }
                    });
            }

            if (st->visibilityCallbackToken == 0)
            {
                st->visibilityCallbackToken = fe.RegisterPropertyChangedCallback(
                    winrt_xaml::UIElement::VisibilityProperty(),
                    [weakSt](winrt_xaml::DependencyObject const& sender, winrt_xaml::DependencyProperty const& /*dp*/) {
                        auto s = weakSt.lock();
                        if (!s || s->isSetting || !s->isHidden) return;
                        try
                        {
                            if (auto elem = sender.try_as<winrt_xaml::FrameworkElement>())
                            {
                                if (elem.Visibility() != winrt_xaml::Visibility::Collapsed)
                                {
                                    s->isSetting = true;
                                    elem.Visibility(winrt_xaml::Visibility::Collapsed);
                                    auto vis = winrt_hosting::ElementCompositionPreview::GetElementVisual(elem);
                                    vis.IsVisible(false);
                                    vis.Opacity(0.0f);
                                    s->isSetting = false;
                                }
                            }
                        }
                        catch (...)
                        {
                            s->isSetting = false;
                        }
                    });
            }

            if (st->opacityCallbackToken == 0)
            {
                st->opacityCallbackToken = fe.RegisterPropertyChangedCallback(
                    winrt_xaml::UIElement::OpacityProperty(),
                    [weakSt](winrt_xaml::DependencyObject const& sender, winrt_xaml::DependencyProperty const& /*dp*/) {
                        auto s = weakSt.lock();
                        if (!s || s->isSetting || !s->isHidden) return;
                        try
                        {
                            if (auto elem = sender.try_as<winrt_xaml::FrameworkElement>())
                            {
                                if (elem.Opacity() != 0.0)
                                {
                                    s->isSetting = true;
                                    elem.Opacity(0.0);
                                    auto vis = winrt_hosting::ElementCompositionPreview::GetElementVisual(elem);
                                    vis.IsVisible(false);
                                    vis.Opacity(0.0f);
                                    s->isSetting = false;
                                }
                            }
                        }
                        catch (...)
                        {
                            s->isSetting = false;
                        }
                    });
            }
        }

        void HideStrokeTarget(std::shared_ptr<StrokeTarget> const& st)
        {
            if (!st) return;
            auto fe = st->element.get();
            if (!fe) return;

            if (!st->hasOriginalVisualState)
            {
                st->originalVisibility = fe.Visibility();
                st->originalOpacity = fe.Opacity();
                st->hasOriginalVisualState = true;
            }
            if (!st->hasOriginalFill)
            {
                winrt_media::Brush orig{ nullptr };
                bool unused = false;
                if (TryGetElementBrush(fe, orig, unused) && orig)
                {
                    st->originalFillBrush = orig;
                    st->hasOriginalFill = true;
                }
            }
            if (!st->hasOriginalShapeStroke)
            {
                if (auto sh = fe.try_as<winrt_shapes::Shape>())
                {
                    auto origStroke = sh.Stroke();
                    if (origStroke)
                    {
                        st->originalShapeStrokeBrush = origStroke;
                        st->hasOriginalShapeStroke = true;
                    }
                }
            }

            winrt_media::SolidColorBrush hidden(winrt_ui::Color{ 0, 0, 0, 0 });
            hidden.Opacity(0.0);
            st->appliedBrush = hidden;
            st->isHidden = true;

            st->isSetting = true;
            TrySetElementBrush(fe, hidden);
            if (auto sh = fe.try_as<winrt_shapes::Shape>())
            {
                sh.Stroke(hidden);
            }
            fe.Opacity(0.0);
            fe.Visibility(winrt_xaml::Visibility::Collapsed);
            auto vis = winrt_hosting::ElementCompositionPreview::GetElementVisual(fe);
            vis.IsVisible(false);
            vis.Opacity(0.0f);
            // 通过空裁剪防止系统 Storyboard 在合成层恢复边框透明度。
            vis.Clip(vis.Compositor().CreateInsetClip(0.0f, 0.0f, 100000.0f, 100000.0f));
            st->isSetting = false;

            EnsureStrokeGuards(st, fe);
        }

        void RestoreStrokeTarget(std::shared_ptr<StrokeTarget> const& st)
        {
            if (!st) return;
            st->isHidden = false;
            auto fe = st->element.get();
            UnregisterStrokeGuards(st, fe);
            st->appliedBrush = nullptr;
            if (!fe) return;

            st->isSetting = true;
            if (st->hasOriginalFill && st->originalFillBrush)
            {
                TrySetElementBrush(fe, st->originalFillBrush);
            }
            if (st->hasOriginalShapeStroke && st->originalShapeStrokeBrush)
            {
                if (auto sh = fe.try_as<winrt_shapes::Shape>())
                {
                    sh.Stroke(st->originalShapeStrokeBrush);
                }
            }
            if (st->hasOriginalVisualState)
            {
                fe.Opacity(st->originalOpacity);
                fe.Visibility(st->originalVisibility);
            }
            else
            {
                fe.Opacity(1.0);
                fe.Visibility(winrt_xaml::Visibility::Visible);
            }
            auto vis = winrt_hosting::ElementCompositionPreview::GetElementVisual(fe);
            vis.Clip(nullptr);
            vis.IsVisible(true);
            vis.Opacity(1.0f);
            st->isSetting = false;
        }

        void ClearCustomVisual(std::shared_ptr<TaskbarTarget> const& target, winrt_xaml::FrameworkElement const& fillFe)
        {
            if (fillFe && target->customVisual)
            {
                try
                {
                    winrt_hosting::ElementCompositionPreview::SetElementChildVisual(fillFe, nullptr);
                }
                catch (...)
                {
                }
            }
            target->customVisual = nullptr;
            target->sizeAnimation = nullptr;
        }

        winrt_comp::CompositionBrush CreateBlurBrush(
            winrt_comp::Compositor const& compositor,
            StyleState const& style)
        {
            float blurAmount = static_cast<float>(style.blurRadius);
            uint8_t tintAlpha = style.a;
            if (blurAmount <= 0.0f)
            {
                return compositor.CreateColorBrush(winrt_ui::Color{ tintAlpha, style.r, style.g, style.b });
            }

            try
            {
                winrt_comp::CompositionBackdropBrush backdropBrush{ nullptr };
                try
                {
                    backdropBrush = compositor.CreateBackdropBrush();
                }
                catch (...)
                {
                    backdropBrush = compositor.CreateHostBackdropBrush();
                }

                auto blurEffect = winrt::make_self<GaussianBlurEffect>();
                blurEffect->Name(L"Blur");
                blurEffect->BlurAmount(blurAmount);
                blurEffect->Source(winrt_comp::CompositionEffectSourceParameter(L"Backdrop"));

                auto tintEffect = winrt::make_self<ColorSourceEffect>();
                tintEffect->Name(L"Tint");
                tintEffect->Color(winrt_ui::Color{ tintAlpha, style.r, style.g, style.b });

                auto compositeEffect = winrt::make_self<CompositeEffect>();
                compositeEffect->Mode(D2D1_COMPOSITE_MODE_SOURCE_OVER);
                compositeEffect->AddSource(*blurEffect);
                compositeEffect->AddSource(*tintEffect);

                auto factory = compositor.CreateEffectFactory(*compositeEffect);
                auto effectBrush = factory.CreateBrush();
                effectBrush.SetSourceParameter(L"Backdrop", backdropBrush);
                return effectBrush;
            }
            catch (winrt::hresult_error const& ex)
            {
                TapLog("TAP", "CreateBlurBrush effect fallback hr=0x%08lX msg=%s",
                    static_cast<unsigned long>(ex.code()),
                    WideToUtf8(std::wstring(ex.message())).c_str());
                return compositor.CreateColorBrush(winrt_ui::Color{ tintAlpha, style.r, style.g, style.b });
            }
            catch (...)
            {
                return compositor.CreateColorBrush(winrt_ui::Color{ tintAlpha, style.r, style.g, style.b });
            }
        }

        void ApplyStyleNow(std::shared_ptr<TaskbarTarget> const& target, StyleState const& style)
        {
            if (!target) return;

            auto fillFe = target->fillElement.get();

            try
            {
                if (style.mode == AppearanceMode::Normal)
                {
                    bool anyStrokeHidden = false;
                    for (auto const& st : target->strokes)
                    {
                        if (st && st->isHidden) anyStrokeHidden = true;
                    }
                    if (!target->hasAppliedFill && !anyStrokeHidden && !target->customVisual)
                    {
                        target->activeStyle = style;
                        return;
                    }

                    if (fillFe)
                    {
                        target->hasAppliedFill = false;
                        UnregisterFillGuard(target, fillFe);
                        ClearCustomVisual(target, fillFe);
                        target->appliedFillBrush = nullptr;

                        if (target->hasOriginalFill && target->originalFillBrush)
                        {
                            target->isSettingFillBrush = true;
                            TrySetElementBrush(fillFe, target->originalFillBrush);
                            if (target->hasOriginalFillShapeStroke && target->originalFillShapeStrokeBrush)
                            {
                                if (auto sh = fillFe.try_as<winrt_shapes::Shape>())
                                {
                                    sh.Stroke(target->originalFillShapeStrokeBrush);
                                }
                            }
                            target->isSettingFillBrush = false;
                        }
                    }

                    for (auto const& st : target->strokes)
                    {
                        RestoreStrokeTarget(st);
                    }

                    target->activeStyle = style;
                    TapLog("TAP", "Restored Normal style for hwnd=0x%llX",
                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(target->hwnd)));
                    return;
                }

                // Non-normal appearance
                if (fillFe)
                {
                    if (!target->hasOriginalFill)
                    {
                        winrt_media::Brush orig{ nullptr };
                        bool isShape = false;
                        if (TryGetElementBrush(fillFe, orig, isShape) && orig)
                        {
                            target->originalFillBrush = orig;
                            target->fillCallbackIsShape = isShape;
                            target->hasOriginalFill = true;
                        }
                    }
                    if (auto sh = fillFe.try_as<winrt_shapes::Shape>())
                    {
                        auto origFillStroke = sh.Stroke();
                        if (origFillStroke && !target->hasOriginalFillShapeStroke)
                        {
                            target->originalFillShapeStrokeBrush = origFillStroke;
                            target->hasOriginalFillShapeStroke = true;
                        }
                    }

                    if (style.mode == AppearanceMode::Opaque)
                    {
                        ClearCustomVisual(target, fillFe);
                        target->appliedFillBrush = winrt_media::SolidColorBrush(winrt_ui::Color{ 255, style.r, style.g, style.b });
                    }
                    else if (style.mode == AppearanceMode::Clear)
                    {
                        ClearCustomVisual(target, fillFe);
                        winrt_media::SolidColorBrush b(winrt_ui::Color{ style.a, style.r, style.g, style.b });
                        if (style.a == 0)
                        {
                            b.Opacity(0.0);
                        }
                        target->appliedFillBrush = b;
                    }
                    else if (style.mode == AppearanceMode::Acrylic)
                    {
                        ClearCustomVisual(target, fillFe);
                        try
                        {
                            winrt_media::AcrylicBrush acrylic;
                            acrylic.BackgroundSource(winrt_media::AcrylicBackgroundSource::Backdrop);
                            acrylic.TintColor(winrt_ui::Color{ 255, style.r, style.g, style.b });
                            acrylic.TintOpacity(static_cast<double>(style.a) / 255.0);
                            acrylic.FallbackColor(winrt_ui::Color{ style.a, style.r, style.g, style.b });
                            target->appliedFillBrush = acrylic;
                        }
                        catch (winrt::hresult_error const& ex)
                        {
                            TapLog("TAP", "AcrylicBrush fallback hr=0x%08lX msg=%s",
                                static_cast<unsigned long>(ex.code()),
                                WideToUtf8(std::wstring(ex.message())).c_str());
                            target->appliedFillBrush = winrt_media::SolidColorBrush(winrt_ui::Color{ style.a, style.r, style.g, style.b });
                        }
                        catch (...)
                        {
                            target->appliedFillBrush = winrt_media::SolidColorBrush(winrt_ui::Color{ style.a, style.r, style.g, style.b });
                        }
                    }
                    else if (style.mode == AppearanceMode::Blur)
                    {
                        if (style.blurRadius <= 0)
                        {
                            ClearCustomVisual(target, fillFe);
                            target->appliedFillBrush = winrt_media::SolidColorBrush(winrt_ui::Color{ style.a, style.r, style.g, style.b });
                        }
                        else
                        {
                            winrt_media::SolidColorBrush transparent(winrt_ui::Color{ 0, 0, 0, 0 });
                            transparent.Opacity(0.0);
                            target->appliedFillBrush = transparent;

                            auto hostVisual = winrt_hosting::ElementCompositionPreview::GetElementVisual(fillFe);
                            auto compositor = hostVisual.Compositor();
                            if (!target->customVisual)
                            {
                                target->customVisual = compositor.CreateSpriteVisual();
                                target->sizeAnimation = compositor.CreateExpressionAnimation(L"host.Size");
                                target->sizeAnimation.SetReferenceParameter(L"host", hostVisual);
                                target->customVisual.StartAnimation(L"Size", target->sizeAnimation);
                                winrt_hosting::ElementCompositionPreview::SetElementChildVisual(fillFe, target->customVisual);
                            }
                            target->customVisual.Brush(CreateBlurBrush(compositor, style));
                            target->customVisual.IsVisible(true);
                        }
                    }

                    target->hasAppliedFill = true;
                    target->isSettingFillBrush = true;
                    TrySetElementBrush(fillFe, target->appliedFillBrush);
                    if (auto sh = fillFe.try_as<winrt_shapes::Shape>())
                    {
                        if (target->hasOriginalFillShapeStroke)
                        {
                            winrt_media::SolidColorBrush clearStroke(winrt_ui::Color{ 0, 0, 0, 0 });
                            clearStroke.Opacity(0.0);
                            sh.Stroke(clearStroke);
                        }
                    }
                    target->isSettingFillBrush = false;
                    EnsureFillGuard(target, fillFe);
                }

                for (auto const& st : target->strokes)
                {
                    if (style.border)
                    {
                        RestoreStrokeTarget(st);
                    }
                    else
                    {
                        HideStrokeTarget(st);
                    }
                }

                target->activeStyle = style;
                TapLog("TAP", "Applied style mode=%d argb=(%u,%u,%u,%u) border=%d blur=%d hwnd=0x%llX fill=%d strokes=%zu",
                    static_cast<int>(style.mode), style.a, style.r, style.g, style.b,
                    style.border ? 1 : 0, style.blurRadius,
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(target->hwnd)),
                    fillFe ? 1 : 0,
                    target->strokes.size());
            }
            catch (winrt::hresult_error const& ex)
            {
                target->isSettingFillBrush = false;
                TapLog("TAP", "ApplyStyleNow hresult_error 0x%08lX: %s",
                    static_cast<unsigned long>(ex.code()),
                    WideToUtf8(std::wstring(ex.message())).c_str());
            }
            catch (...)
            {
                target->isSettingFillBrush = false;
                TapLog("TAP", "ApplyStyleNow unknown exception");
            }
        }

        void ApplyStyleOnDispatcher(std::shared_ptr<TaskbarTarget> const& target, StyleState const& style, bool waitForCompletion = false)
        {
            if (!target) return;
            auto disp = target->dispatcher;
            if (!disp)
            {
                return;
            }

            try
            {
                if (disp.HasThreadAccess())
                {
                    ApplyStyleNow(target, style);
                }
                else if (waitForCompletion)
                {
                    HANDLE rawEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                    if (!rawEvent)
                    {
                        disp.RunAsync(
                            winrt::Windows::UI::Core::CoreDispatcherPriority::High,
                            [this, target, style]() {
                                ApplyStyleNow(target, style);
                            });
                        return;
                    }

                    std::shared_ptr<void> doneEvent(rawEvent, [](void* h) {
                        if (h) CloseHandle(static_cast<HANDLE>(h));
                    });

                    auto asyncOp = disp.RunAsync(
                        winrt::Windows::UI::Core::CoreDispatcherPriority::High,
                        [this, target, style, doneEvent]() {
                            ApplyStyleNow(target, style);
                            SetEvent(static_cast<HANDLE>(doneEvent.get()));
                        });
                    (void)asyncOp;
                    WaitForSingleObject(static_cast<HANDLE>(doneEvent.get()), 500);
                }
                else
                {
                    disp.RunAsync(
                        winrt::Windows::UI::Core::CoreDispatcherPriority::High,
                        [this, target, style]() {
                            ApplyStyleNow(target, style);
                        });
                }
            }
            catch (...)
            {
            }
        }

        void RestoreAllTargets(bool waitForCompletion = false)
        {
            std::vector<std::shared_ptr<TaskbarTarget>> targets;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_pendingStyles.clear();
                m_pendingGlobalStyle.reset();
                for (auto& kv : m_targets)
                {
                    targets.push_back(kv.second);
                }
            }

            StyleState normal{};
            normal.mode = AppearanceMode::Normal;
            for (auto& t : targets)
            {
                ApplyStyleOnDispatcher(t, normal, waitForCompletion);
            }
        }

        void DispatchCommand(TaskbarStyleCommand const& cmd)
        {
            if (cmd.cmd == "ping")
            {
                TapLog("TAP", "Received ping from host");
                return;
            }

            if (cmd.cmd == "restore_all")
            {
                TapLog("TAP", "Received restore_all");
                RestoreAllTargets(true);
                return;
            }

            if (cmd.cmd == "restore")
            {
                HWND hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(cmd.hwnd));
                std::shared_ptr<TaskbarTarget> target;
                {
                    std::lock_guard<std::mutex> lock(m_mutex);
                    m_pendingStyles.erase(hwnd);
                    auto it = m_targets.find(hwnd);
                    if (it != m_targets.end()) target = it->second;
                }
                if (target)
                {
                    StyleState normal{};
                    normal.mode = AppearanceMode::Normal;
                    ApplyStyleOnDispatcher(target, normal);
                }
                return;
            }

            if (cmd.cmd == "apply")
            {
                StyleState style{};
                style.mode = static_cast<AppearanceMode>(cmd.mode);
                style.a = cmd.a;
                style.r = cmd.r;
                style.g = cmd.g;
                style.b = cmd.b;
                style.border = cmd.border;
                style.blurRadius = cmd.blurRadius;

                HWND hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(cmd.hwnd));
                std::vector<std::shared_ptr<TaskbarTarget>> targetsToApply;
                {
                    std::lock_guard<std::mutex> lock(m_mutex);
                    if (hwnd)
                    {
                        m_pendingStyles[hwnd] = style;
                        auto it = m_targets.find(hwnd);
                        if (it != m_targets.end())
                        {
                            targetsToApply.push_back(it->second);
                        }
                    }
                    else
                    {
                        m_pendingGlobalStyle = style;
                        for (auto& kv : m_targets)
                        {
                            targetsToApply.push_back(kv.second);
                        }
                    }
                }

                for (auto& t : targetsToApply)
                {
                    ApplyStyleOnDispatcher(t, style);
                }
            }
        }

        void BridgePipeLoop()
        {
            AddRef();
            struct SelfReleaseGuard
            {
                TaskbarTapSite* self;
                ~SelfReleaseGuard() { self->Release(); }
            } selfGuard{ this };

            std::wstring pipeName = GetBridgePipeName(GetCurrentProcessId());
            TapLog("TAP", "BridgePipeLoop connecting to %s", WideToUtf8(pipeName).c_str());

            HANDLE hPipe = INVALID_HANDLE_VALUE;
            for (int attempt = 0; attempt < 40 && m_running.load(std::memory_order_acquire); ++attempt)
            {
                hPipe = CreateFileW(
                    pipeName.c_str(),
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    nullptr,
                    OPEN_EXISTING,
                    0,
                    nullptr);
                if (hPipe != INVALID_HANDLE_VALUE)
                {
                    break;
                }
                Sleep(100);
            }

            if (hPipe == INVALID_HANDLE_VALUE)
            {
                TapLog("TAP", "ERROR: BridgePipeLoop failed to connect err=%lu", GetLastError());
                return;
            }

            {
                std::lock_guard<std::mutex> lock(m_mutex);
                if (!m_running.load(std::memory_order_acquire))
                {
                    CloseHandle(hPipe);
                    return;
                }
                m_pipeHandle = hPipe;
            }

            TapLog("TAP", "BridgePipeLoop connected!");

            std::string pending;
            char buffer[2048];
            while (m_running.load(std::memory_order_acquire))
            {
                DWORD bytesRead = 0;
                BOOL ok = ReadFile(hPipe, buffer, sizeof(buffer), &bytesRead, nullptr);
                if (!ok || bytesRead == 0)
                {
                    break;
                }

                pending.append(buffer, bytesRead);
                size_t nl = 0;
                while ((nl = pending.find('\n')) != std::string::npos)
                {
                    std::string line = pending.substr(0, nl);
                    pending.erase(0, nl + 1);
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    if (line.empty()) continue;

                    TaskbarStyleCommand cmd;
                    if (JsonLite::ParseCommand(line, cmd))
                    {
                        DispatchCommand(cmd);
                    }
                }
            }

            TapLog("TAP", "BridgePipeLoop disconnected -> restoring taskbars");
            RestoreAllTargets(true);
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                if (m_pipeHandle == hPipe)
                {
                    CloseHandle(m_pipeHandle);
                    m_pipeHandle = INVALID_HANDLE_VALUE;
                }
            }
            m_running.store(false, std::memory_order_release);
            UnadviseAndClearSite();
        }

        std::atomic<LONG> m_refCount{ 1 };
        std::atomic<bool> m_running{ false };
        std::mutex m_mutex;

        winrt::com_ptr<IUnknown> m_site;
        winrt::com_ptr<IXamlDiagnostics> m_xamlDiag;
        winrt::com_ptr<IVisualTreeService3> m_treeService;

        std::unordered_map<InstanceHandle, NodeRecord> m_nodes;
        std::unordered_map<InstanceHandle, PendingCandidate> m_pendingCandidates;
        std::unordered_map<HWND, std::shared_ptr<TaskbarTarget>> m_targets;
        std::unordered_map<HWND, StyleState> m_pendingStyles;
        std::optional<StyleState> m_pendingGlobalStyle;

        HANDLE m_pipeHandle = INVALID_HANDLE_VALUE;
        std::thread m_pipeThread;
    };

    class TaskbarTapClassFactory final : public IClassFactory
    {
    public:
        TaskbarTapClassFactory()
        {
            g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
        }

        ~TaskbarTapClassFactory()
        {
            g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
        }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;
            if (riid == __uuidof(IUnknown) || riid == __uuidof(IClassFactory))
            {
                *ppvObject = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef() override
        {
            return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
        }

        ULONG STDMETHODCALLTYPE Release() override
        {
            ULONG remaining = static_cast<ULONG>(m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1);
            if (remaining == 0)
            {
                delete this;
            }
            return remaining;
        }

        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;
            if (pUnkOuter) return CLASS_E_NOAGGREGATION;

            auto* site = new (std::nothrow) TaskbarTapSite();
            if (!site) return E_OUTOFMEMORY;

            HRESULT hr = site->QueryInterface(riid, ppvObject);
            site->Release();
            return hr;
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override
        {
            if (fLock)
            {
                g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
            }
            else
            {
                g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
            }
            return S_OK;
        }

    private:
        std::atomic<LONG> m_refCount{ 1 };
    };
}

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != ToneLux::TaskbarTap::CLSID_ToneLuxTaskbarTap)
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto* factory = new (std::nothrow) TaskbarTapClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

extern "C" HRESULT __stdcall DllCanUnloadNow()
{
    return g_moduleRefCount.load(std::memory_order_acquire) == 0 ? S_OK : S_FALSE;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID /*lpReserved*/)
{
    if (ul_reason_for_call == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}
