import Cocoa
import SwiftUI
import NaturalLanguage
import AVFoundation
import CommonCrypto

struct TranslationRecord: Identifiable, Codable, Equatable {
    let id: UUID
    let createdAt: Date
    let sourceText: String
    let targetText: String
    let sourceLang: String
    let targetLang: String
    let engine: String

    init(
        id: UUID = UUID(),
        createdAt: Date = Date(),
        sourceText: String,
        targetText: String,
        sourceLang: String,
        targetLang: String,
        engine: String = "谷歌翻译"
    ) {
        self.id = id
        self.createdAt = createdAt
        self.sourceText = sourceText
        self.targetText = targetText
        self.sourceLang = sourceLang
        self.targetLang = targetLang
        self.engine = engine
    }
}

final class TranslationStore: ObservableObject {
    static let shared = TranslationStore()

    @Published private(set) var entries: [TranslationRecord] = []
    private let indexURL: URL
    private let maxEntries = 100

    private init() {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
        let root = appSupport.appendingPathComponent("ShotX", isDirectory: true)
        indexURL = root.appendingPathComponent("translation_history.json")
        try? FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        load()
    }

    func add(source: String, target: String, from: String, to: String, engine: String) {
        guard !source.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        entries.removeAll { $0.sourceText == source && $0.targetText == target }
        let entry = TranslationRecord(
            sourceText: source,
            targetText: target,
            sourceLang: from,
            targetLang: to,
            engine: engine
        )
        entries.insert(entry, at: 0)
        if entries.count > maxEntries {
            entries = Array(entries.prefix(maxEntries))
        }
        save()
    }

    func remove(_ entry: TranslationRecord) {
        entries.removeAll { $0.id == entry.id }
        save()
    }

    func clear() {
        entries.removeAll()
        save()
    }

    private func load() {
        guard let data = try? Data(contentsOf: indexURL),
              let decoded = try? JSONDecoder().decode([TranslationRecord].self, from: data) else {
            return
        }
        entries = decoded
    }

    private func save() {
        guard let data = try? JSONEncoder().encode(entries) else { return }
        try? data.write(to: indexURL, options: .atomic)
    }
}

// MARK: - Translation Service (API)

enum TranslationLanguage: String, CaseIterable, Identifiable {
    case auto = "auto"
    case zh = "zh"
    case en = "en"
    case ja = "ja"
    case ko = "ko"
    case fr = "fr"
    case de = "de"
    case es = "es"
    case ru = "ru"

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .auto: return "自动检测"
        case .zh: return "中文 (简体)"
        case .en: return "英语"
        case .ja: return "日语"
        case .ko: return "韩语"
        case .fr: return "法语"
        case .de: return "德语"
        case .es: return "西班牙语"
        case .ru: return "俄语"
        }
    }
}

enum TranslationService {
    static func translate(
        text: String,
        from source: String = "auto",
        to target: String = "auto"
    ) async -> (translatedText: String, detectedSource: String) {
        let primary = PreferencesStore.shared.enabledTranslationPlatforms.first ?? PreferencesStore.shared.translationPlatform
        return await translate(text: text, using: primary, from: source, to: target)
    }

    static func translate(
        text: String,
        using platform: TranslationPlatform,
        from source: String = "auto",
        to target: String = "auto"
    ) async -> (translatedText: String, detectedSource: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return ("", "") }

        var destLang = target
        if destLang == "auto" {
            let containsChinese = trimmed.unicodeScalars.contains { $0.value >= 0x4E00 && $0.value <= 0x9FA5 }
            destLang = containsChinese ? "en" : "zh"
        }

        let sourceLang = (source == "auto") ? "auto" : source

        switch platform {
        case .google:
            return await translateGoogleFree(text: trimmed, sourceLang: sourceLang, destLang: destLang, rawSource: source)
        case .baidu:
            let appid = PreferencesStore.shared.baiduTranslateAppId.trimmingCharacters(in: .whitespacesAndNewlines)
            let key = PreferencesStore.shared.baiduTranslateSecretKey.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !appid.isEmpty, !key.isEmpty else {
                return ("（未配置百度翻译 APP ID / 密钥）", sourceLang)
            }
            if let result = await translateBaidu(text: trimmed, from: sourceLang, to: destLang) {
                return (result, sourceLang)
            }
            return ("（百度翻译请求失败，请检查网络或密钥）", sourceLang)
        case .youdao:
            let appKey = PreferencesStore.shared.youdaoTranslateAppKey.trimmingCharacters(in: .whitespacesAndNewlines)
            let appSecret = PreferencesStore.shared.youdaoTranslateAppSecret.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !appKey.isEmpty, !appSecret.isEmpty else {
                return ("（未配置有道智云 AppKey / Secret）", sourceLang)
            }
            if let result = await translateYoudao(text: trimmed, from: sourceLang, to: destLang, appKey: appKey, appSecret: appSecret) {
                return (result, sourceLang)
            }
            return ("（有道翻译请求失败，请检查网络或密钥）", sourceLang)
        case .tencent:
            let sid = PreferencesStore.shared.tencentTranslateSecretId.trimmingCharacters(in: .whitespacesAndNewlines)
            let skey = PreferencesStore.shared.tencentTranslateSecretKey.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !sid.isEmpty, !skey.isEmpty else {
                return ("（未配置腾讯云 SecretId / SecretKey）", sourceLang)
            }
            return ("（腾讯云 TMT 签名接口暂未启用，建议使用谷歌/百度/有道）", sourceLang)
        }
    }

    private static func translateGoogleFree(
        text: String,
        sourceLang: String,
        destLang: String,
        rawSource: String
    ) async -> (translatedText: String, detectedSource: String) {
        let ua = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        if let encoded = text.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            for client in ["dict-chrome-ex", "gtx"] {
                let urlString = "https://translate.googleapis.com/translate_a/single?client=\(client)&sl=\(sourceLang)&tl=\(destLang)&dt=t&q=\(encoded)"
                if let url = URL(string: urlString) {
                    var request = URLRequest(url: url)
                    request.timeoutInterval = 6.0
                    request.setValue(ua, forHTTPHeaderField: "User-Agent")
                    if let (data, resp) = try? await URLSession.shared.data(for: request),
                       let http = resp as? HTTPURLResponse, (200...299).contains(http.statusCode),
                       let json = try? JSONSerialization.jsonObject(with: data) as? [Any],
                       let sentences = json.first as? [Any] {
                        var result = ""
                        for s in sentences {
                            if let piece = s as? [Any], let textPiece = piece.first as? String {
                                result += textPiece
                            }
                        }
                        let detected = (json.count > 2 ? json[2] as? String : nil) ?? "auto"
                        if !result.isEmpty {
                            return (result, detected)
                        }
                    }
                }
            }

            // Fallback: MyMemory API
            let srcPair: String
            if rawSource == "auto" {
                let hasCJK = text.unicodeScalars.contains { $0.value >= 0x4E00 && $0.value <= 0x9FA5 }
                srcPair = hasCJK ? "zh-CN" : "en"
            } else {
                srcPair = rawSource
            }
            let pair = "\(srcPair)|\(destLang == "zh" ? "zh-CN" : destLang)"
            let urlString = "https://api.mymemory.translated.net/get?q=\(encoded)&langpair=\(pair.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? pair)"
            if let url = URL(string: urlString),
               let (data, _) = try? await URLSession.shared.data(from: url),
               let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
               let resData = json["responseData"] as? [String: Any],
               let translation = resData["translatedText"] as? String,
               !translation.isEmpty {
                return (translation, rawSource)
            }
        }

        return ("（翻译接口繁忙，请稍候重试）", rawSource)
    }

    private static func translateYoudao(text: String, from: String, to: String, appKey: String, appSecret: String) async -> String? {
        let salt = UUID().uuidString
        let curtime = "\(Int(Date().timeIntervalSince1970))"
        let input: String
        if text.count <= 20 {
            input = text
        } else {
            let prefix = text.prefix(10)
            let suffix = text.suffix(10)
            input = "\(prefix)\(text.count)\(suffix)"
        }
        let sign = sha256("\(appKey)\(input)\(salt)\(curtime)\(appSecret)")
        let yFrom = (from == "auto") ? "auto" : (from == "zh" ? "zh-CHS" : from)
        let yTo = (to == "zh") ? "zh-CHS" : to

        guard let url = URL(string: "https://openapi.youdao.com/api") else { return nil }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 6.0
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        var comps = URLComponents()
        comps.queryItems = [
            URLQueryItem(name: "q", value: text),
            URLQueryItem(name: "from", value: yFrom),
            URLQueryItem(name: "to", value: yTo),
            URLQueryItem(name: "appKey", value: appKey),
            URLQueryItem(name: "salt", value: salt),
            URLQueryItem(name: "sign", value: sign),
            URLQueryItem(name: "signType", value: "v3"),
            URLQueryItem(name: "curtime", value: curtime)
        ]
        req.httpBody = comps.percentEncodedQuery?.data(using: .utf8)

        guard let (data, _) = try? await URLSession.shared.data(for: req),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let list = json["translation"] as? [String],
              !list.isEmpty else {
            return nil
        }
        return list.joined(separator: "\n")
    }

    private static func sha256(_ string: String) -> String {
        let length = Int(CC_SHA256_DIGEST_LENGTH)
        var digest = [UInt8](repeating: 0, count: length)
        if let d = string.data(using: .utf8) {
            _ = d.withUnsafeBytes { (body: UnsafeRawBufferPointer) in
                CC_SHA256(body.baseAddress, CC_LONG(d.count), &digest)
            }
        }
        return (0..<length).map { String(format: "%02x", digest[$0]) }.joined()
    }

    private static func translateBaidu(text: String, from: String, to: String) async -> String? {
        let appid = PreferencesStore.shared.baiduTranslateAppId.trimmingCharacters(in: .whitespacesAndNewlines)
        let key = PreferencesStore.shared.baiduTranslateSecretKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !appid.isEmpty, !key.isEmpty else { return nil }

        let salt = "\(Int(Date().timeIntervalSince1970))"
        let signStr = "\(appid)\(text)\(salt)\(key)"
        let sign = md5(signStr)

        let baiduFrom = (from == "zh") ? "zh" : ((from == "en") ? "en" : "auto")
        let baiduTo = (to == "zh") ? "zh" : "en"

        guard let encodedQ = text.addingPercentEncoding(withAllowedCharacters: .alphanumerics) else { return nil }
        let urlStr = "https://fanyi-api.baidu.com/api/trans/vip/translate?q=\(encodedQ)&from=\(baiduFrom)&to=\(baiduTo)&appid=\(appid)&salt=\(salt)&sign=\(sign)"
        guard let url = URL(string: urlStr) else { return nil }

        var req = URLRequest(url: url)
        req.timeoutInterval = 6.0
        guard let (data, _) = try? await URLSession.shared.data(for: req),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let transResult = json["trans_result"] as? [[String: Any]] else {
            return nil
        }

        let dsts = transResult.compactMap { $0["dst"] as? String }
        return dsts.joined(separator: "\n")
    }

    private static func md5(_ string: String) -> String {
        let length = Int(CC_MD5_DIGEST_LENGTH)
        var digest = [UInt8](repeating: 0, count: length)
        if let d = string.data(using: .utf8) {
            _ = d.withUnsafeBytes { (body: UnsafeRawBufferPointer) in
                CC_MD5(body.baseAddress, CC_LONG(d.count), &digest)
            }
        }
        return (0..<length).map { String(format: "%02x", digest[$0]) }.joined()
    }

    private static let speechSynthesizer = AVSpeechSynthesizer()

    static func speak(text: String, language: String) {
        let utterance = AVSpeechUtterance(string: text)
        let bcp47: String
        switch language {
        case "zh": bcp47 = "zh-CN"
        case "en": bcp47 = "en-US"
        case "ja": bcp47 = "ja-JP"
        case "ko": bcp47 = "ko-KR"
        case "fr": bcp47 = "fr-FR"
        case "de": bcp47 = "de-DE"
        case "es": bcp47 = "es-ES"
        case "ru": bcp47 = "ru-RU"
        default:
            let containsChinese = text.unicodeScalars.contains { $0.value >= 0x4E00 && $0.value <= 0x9FA5 }
            bcp47 = containsChinese ? "zh-CN" : "en-US"
        }
        utterance.voice = AVSpeechSynthesisVoice(language: bcp47)
        utterance.rate = 0.5
        speechSynthesizer.stopSpeaking(at: .immediate)
        speechSynthesizer.speak(utterance)
    }
}

// MARK: - View Model (Reactive state)

struct EngineTranslationResult: Identifiable {
    let id: TranslationPlatform
    var platform: TranslationPlatform
    var translatedText: String
    var isTranslating: Bool
}

final class TranslationViewModel: ObservableObject {
    @Published var inputText: String = ""
    @Published var translatedText: String = ""
    @Published var engineResults: [EngineTranslationResult] = []
    @Published var sourceLanguage: TranslationLanguage = .auto
    @Published var targetLanguage: TranslationLanguage = .auto
    @Published var isPinned: Bool = true {
        didSet {
            UserDefaults.standard.set(isPinned, forKey: "com.shotx.translation.isPinned")
        }
    }
    @Published var isTranslating: Bool = false
    @Published var engineName: String = "谷歌翻译"
    private var translationGeneration: Int = 0

    init() {
        if UserDefaults.standard.object(forKey: "com.shotx.translation.isPinned") != nil {
            isPinned = UserDefaults.standard.bool(forKey: "com.shotx.translation.isPinned")
        }
        syncEnabledEngines()
    }

    func syncEnabledEngines() {
        let enabled = PreferencesStore.shared.enabledTranslationPlatforms
        let platforms = enabled.isEmpty ? [.google] : enabled
        engineName = platforms.count == 1 ? platforms[0].displayName : "已启用 \(platforms.count) 个翻译平台"

        let currentIds = engineResults.map { $0.platform }
        if currentIds != platforms {
            let oldMap = Dictionary(uniqueKeysWithValues: engineResults.map { ($0.platform, $0.translatedText) })
            engineResults = platforms.map { p in
                EngineTranslationResult(id: p, platform: p, translatedText: oldMap[p] ?? "", isTranslating: false)
            }
        }
    }

    func performTranslation() {
        syncEnabledEngines()
        let text = inputText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else {
            translatedText = ""
            for i in engineResults.indices {
                engineResults[i].translatedText = ""
                engineResults[i].isTranslating = false
            }
            isTranslating = false
            return
        }

        translationGeneration += 1
        let gen = translationGeneration
        isTranslating = true
        let platforms = engineResults.map { $0.platform }
        for i in engineResults.indices {
            engineResults[i].isTranslating = true
        }

        let srcRaw = sourceLanguage.rawValue
        let dstRaw = targetLanguage.rawValue
        let srcDisplay = sourceLanguage.displayName
        let dstDisplay = targetLanguage.displayName

        Task {
            var firstValidText: String?
            var firstValidEngine: String?

            await withTaskGroup(of: (TranslationPlatform, String).self) { group in
                for platform in platforms {
                    group.addTask {
                        let res = await TranslationService.translate(
                            text: text,
                            using: platform,
                            from: srcRaw,
                            to: dstRaw
                        )
                        return (platform, res.translatedText)
                    }
                }

                for await (platform, resultText) in group {
                    if firstValidText == nil && !resultText.isEmpty && !resultText.hasPrefix("（") {
                        firstValidText = resultText
                        firstValidEngine = platform.displayName
                    }
                    let capturedFirst = firstValidText
                    await MainActor.run {
                        guard self.translationGeneration == gen else { return }
                        if let idx = self.engineResults.firstIndex(where: { $0.platform == platform }) {
                            self.engineResults[idx].translatedText = resultText
                            self.engineResults[idx].isTranslating = false
                        }
                        if let valid = capturedFirst {
                            self.translatedText = valid
                        }
                    }
                }
            }

            let finalValid = firstValidText
            let finalEngine = firstValidEngine
            await MainActor.run {
                guard self.translationGeneration == gen else { return }
                self.isTranslating = false
                if let valid = finalValid {
                    self.translatedText = valid
                    TranslationStore.shared.add(
                        source: text,
                        target: valid,
                        from: srcDisplay,
                        to: dstDisplay,
                        engine: finalEngine ?? self.engineName
                    )
                }
            }
        }
    }

    func swapLanguages() {
        var curSrc = sourceLanguage
        var curDst = targetLanguage

        if curSrc == .auto {
            let containsChinese = inputText.unicodeScalars.contains { $0.value >= 0x4E00 && $0.value <= 0x9FA5 }
            curSrc = containsChinese ? .zh : .en
        }
        if curDst == .auto {
            curDst = (curSrc == .zh) ? .en : .zh
        }

        sourceLanguage = curDst
        targetLanguage = curSrc

        if !translatedText.isEmpty {
            let temp = inputText
            inputText = translatedText
            translatedText = temp
        }

        performTranslation()
    }
}

// MARK: - Translation Window Controller

final class TranslationController {
    static let shared = TranslationController()
    private(set) var window: FloatingKeyPanel?
    private var hosting: FirstMouseHostingView<TranslationWindowView>?
    private var outsideClickToken: EventMonitorToken?
    let viewModel = TranslationViewModel()

    func show(text: String = "") {
        viewModel.syncEnabledEngines()
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty {
            viewModel.inputText = trimmed
            viewModel.performTranslation()
        } else {
            // When user opens translation window directly, clear previous text so it doesn't show old content
            viewModel.inputText = ""
            viewModel.translatedText = ""
        }

        if let w = window {
            updateWindowLevel(w)
            if !w.isVisible {
                let mouse = NSEvent.mouseLocation
                let screen = NSScreen.screens.first(where: { $0.frame.contains(mouse) }) ?? NSScreen.main
                if let s = screen {
                    var origin = NSPoint(x: mouse.x - w.frame.width / 2, y: mouse.y - w.frame.height / 2)
                    origin.x = max(s.frame.minX + 20, min(s.frame.maxX - w.frame.width - 20, origin.x))
                    origin.y = max(s.frame.minY + 20, min(s.frame.maxY - w.frame.height - 20, origin.y))
                    w.setFrameOrigin(origin)
                }
            }
            w.makeKeyAndOrderFront(nil)
            w.orderFrontRegardless()
            NSApp.activate(ignoringOtherApps: true)
            return
        }

        let view = TranslationWindowView(
            viewModel: viewModel,
            onClose: { [weak self] in
                self?.dismiss()
            },
            onPinToggled: { [weak self] _ in
                if let win = self?.window {
                    self?.updateWindowLevel(win)
                }
            }
        )
        // 关键优化：使用 FirstMouseHostingView，解决窗口失焦后必须点击 2 次才触发按钮的问题（支持第 1 次点击直接响应）
        let h = FirstMouseHostingView(rootView: view)
        self.hosting = h

        let size = NSSize(width: 480, height: 470)
        h.frame = NSRect(origin: .zero, size: size)

        // Use FloatingKeyPanel so borderless panel can become key and accept keyboard input!
        let panel = FloatingKeyPanel(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.borderless, .resizable],
            backing: .buffered,
            defer: false
        )
        panel.isMovableByWindowBackground = true
        panel.isFloatingPanel = true
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.contentView = h
        panel.isReleasedWhenClosed = false
        panel.hasShadow = true
        panel.backgroundColor = .clear
        panel.isOpaque = false

        let mouse = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { $0.frame.contains(mouse) }) ?? NSScreen.main ?? NSScreen.screens.first
        if let s = screen {
            var origin = NSPoint(x: mouse.x - size.width / 2, y: mouse.y - size.height / 2)
            origin.x = max(s.frame.minX + 20, min(s.frame.maxX - size.width - 20, origin.x))
            origin.y = max(s.frame.minY + 20, min(s.frame.maxY - size.height - 20, origin.y))
            panel.setFrame(NSRect(origin: origin, size: size), display: true)
        }

        panel.onDismiss = { [weak self] in
            self?.dismiss()
        }
        panel.orderFrontRegardless()
        panel.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        self.window = panel

        updateWindowLevel(panel)
    }

    func updateWindowLevel(_ panel: NSPanel) {
        panel.level = .floating
        if viewModel.isPinned {
            teardownOutsideClickMonitor()
        } else {
            setupOutsideClickMonitor()
        }
        panel.orderFrontRegardless()
    }

    private func setupOutsideClickMonitor() {
        teardownOutsideClickMonitor()
        guard !viewModel.isPinned else { return }
        outsideClickToken = EventMonitorToken(global: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
            guard let self = self, let win = self.window, !self.viewModel.isPinned else { return }
            let loc = NSEvent.mouseLocation
            // 点击翻译窗口外部区域直接关闭窗口
            if !win.frame.contains(loc) {
                DispatchQueue.main.async {
                    self.dismiss()
                }
            }
        }
    }

    private func teardownOutsideClickMonitor() {
        outsideClickToken = nil
    }

    func dismiss() {
        teardownOutsideClickMonitor()
        window?.orderOut(nil)
        window = nil
        hosting = nil
        // 关键：关闭翻译窗口后让出焦点，恢复先前激活的宿主应用，确保下一次按快捷键立即响应
        if let prev = AppDelegate.lastExternalApp, !prev.isTerminated {
            prev.activate(options: [.activateIgnoringOtherApps])
        }
    }
}

// MARK: - Translation View (444.jpg)

struct TranslationWindowView: View {
    @ObservedObject var viewModel: TranslationViewModel
    let onClose: () -> Void
    var onPinToggled: ((Bool) -> Void)? = nil

    var body: some View {
        VStack(spacing: 12) {
            // Top Bar: Pin & Action buttons (444.jpg)
            HStack(spacing: 10) {
                Button {
                    viewModel.isPinned.toggle()
                    onPinToggled?(viewModel.isPinned)
                } label: {
                    Image(systemName: viewModel.isPinned ? "pin.fill" : "pin")
                        .font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(viewModel.isPinned ? Color.primary : Color.secondary)
                        .rotationEffect(.degrees(45))
                }
                .buttonStyle(.plain)
                .help(viewModel.isPinned ? "已置顶（始终保持在最前）" : "点击置顶窗口")

                Spacer()

                HStack(spacing: 8) {
                    // 历史记录按钮
                    Button {
                        if let appDelegate = NSApp.delegate as? AppDelegate {
                            appDelegate.showHistoryCategory(.translation)
                        }
                    } label: {
                        ZStack {
                            Circle()
                                .fill(Color.blue)
                                .frame(width: 26, height: 26)
                            Image(systemName: "clock.arrow.circlepath")
                                .font(.system(size: 12, weight: .bold))
                                .foregroundStyle(.white)
                        }
                    }
                    .buttonStyle(.plain)
                    .help("翻译历史记录")

                    // 设置按钮
                    Button {
                        if let appDelegate = NSApp.delegate as? AppDelegate {
                            appDelegate.showSettings()
                        }
                    } label: {
                        ZStack {
                            Circle()
                                .fill(Color.blue)
                                .frame(width: 26, height: 26)
                            Image(systemName: "gearshape.fill")
                                .font(.system(size: 12, weight: .bold))
                                .foregroundStyle(.white)
                        }
                    }
                    .buttonStyle(.plain)
                    .help("偏好设置")

                    // 关闭按钮
                    Button {
                        onClose()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 10, weight: .bold))
                            .foregroundStyle(.secondary)
                            .frame(width: 24, height: 24)
                            .background(Color.primary.opacity(0.06))
                            .clipShape(Circle())
                    }
                    .buttonStyle(.plain)
                    .help("关闭翻译窗口")
                }
            }
            .padding(.horizontal, 16)
            .padding(.top, 14)

            // Source Text Card (Editable InterceptingTextEditor: Enter to Translate)
            VStack(alignment: .leading, spacing: 6) {
                InterceptingTextEditor(text: $viewModel.inputText, isEditable: true, onEnter: {
                    viewModel.performTranslation()
                })
                .frame(minHeight: 80, maxHeight: 110)

                HStack(spacing: 14) {
                    Button {
                        TranslationService.speak(text: viewModel.inputText, language: viewModel.sourceLanguage.rawValue)
                    } label: {
                        Image(systemName: "speaker.wave.2")
                            .font(.system(size: 14))
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                    .help("朗读原文")

                    Button {
                        copyToClipboard(viewModel.inputText)
                    } label: {
                        Image(systemName: "doc.on.doc")
                            .font(.system(size: 13))
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                    .help("复制原文")

                    Spacer()

                    Text("\(viewModel.inputText.count) 字")
                        .font(.system(size: 11))
                        .foregroundStyle(.tertiary)
                }
                .padding(.top, 2)
            }
            .padding(12)
            .background(Color(NSColor.textBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 12))
            .padding(.horizontal, 16)

            // Language Selector Bar (444.jpg)
            HStack(spacing: 12) {
                Spacer()

                Menu {
                    ForEach(TranslationLanguage.allCases) { lang in
                        Button(lang.displayName) {
                            viewModel.sourceLanguage = lang
                            viewModel.performTranslation()
                        }
                    }
                } label: {
                    Text(viewModel.sourceLanguage.displayName)
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(.primary)
                }
                .menuStyle(.borderlessButton)
                .buttonStyle(.plain)

                Button {
                    viewModel.swapLanguages()
                } label: {
                    Image(systemName: "arrow.left.arrow.right")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(Color.accentColor)
                        .padding(.horizontal, 4)
                }
                .buttonStyle(.plain)
                .help("互换语言并重新翻译")

                Menu {
                    ForEach(TranslationLanguage.allCases.filter { $0 != .auto }) { lang in
                        Button(lang.displayName) {
                            viewModel.targetLanguage = lang
                            viewModel.performTranslation()
                        }
                    }
                } label: {
                    Text(viewModel.targetLanguage == .auto ? "自动选择" : viewModel.targetLanguage.displayName)
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(.primary)
                }
                .menuStyle(.borderlessButton)
                .buttonStyle(.plain)

                Spacer()
            }
            .padding(.vertical, 6)
            .background(Color(NSColor.controlBackgroundColor).opacity(0.6))
            .clipShape(RoundedRectangle(cornerRadius: 8))
            .padding(.horizontal, 16)

            // Multi-Engine Translation Result Cards (Scrollable when multiple platforms are enabled)
            ScrollView {
                VStack(spacing: 10) {
                    ForEach($viewModel.engineResults) { $item in
                        VStack(alignment: .leading, spacing: 8) {
                            // Engine Header
                            HStack(spacing: 6) {
                                ZStack {
                                    Circle()
                                        .fill(item.platform == .google ? Color.red.opacity(0.85) : Color.blue)
                                        .frame(width: 18, height: 18)
                                    Text(item.platform == .google ? "G" : "译")
                                        .font(.system(size: 10, weight: .bold))
                                        .foregroundStyle(.white)
                                }

                                Text(item.platform.displayName)
                                    .font(.system(size: 12, weight: .medium))
                                    .foregroundStyle(.secondary)

                                Spacer()

                                if item.isTranslating {
                                    ProgressView()
                                        .scaleEffect(0.6)
                                        .frame(width: 16, height: 16)
                                }
                            }

                            // Translated Content (Editable InterceptingTextEditor)
                            InterceptingTextEditor(text: $item.translatedText, isEditable: true, onEnter: nil)
                                .frame(minHeight: viewModel.engineResults.count > 1 ? 64 : 84, maxHeight: 115)

                            // Actions: Speak & Copy
                            HStack(spacing: 14) {
                                Button {
                                    TranslationService.speak(text: item.translatedText, language: viewModel.targetLanguage.rawValue)
                                } label: {
                                    Image(systemName: "speaker.wave.2")
                                        .font(.system(size: 14))
                                        .foregroundStyle(.secondary)
                                }
                                .buttonStyle(.plain)
                                .help("朗读译文")
                                .disabled(item.translatedText.isEmpty)

                                Button {
                                    copyToClipboard(item.translatedText)
                                } label: {
                                    Image(systemName: "doc.on.doc")
                                        .font(.system(size: 13))
                                        .foregroundStyle(.secondary)
                                }
                                .buttonStyle(.plain)
                                .help("复制译文")
                                .disabled(item.translatedText.isEmpty)

                                Spacer()
                            }
                        }
                        .padding(12)
                        .background(Color(NSColor.textBackgroundColor))
                        .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                }
                .padding(.horizontal, 16)
                .padding(.bottom, 14)
            }
        }
        .frame(width: 480, height: 470)
        .background(
            RoundedRectangle(cornerRadius: 16)
                .fill(Color(NSColor.windowBackgroundColor))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 16)
                .strokeBorder(Color.primary.opacity(0.12), lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 16))
    }

    private func debounceTranslation() {
        NSObject.cancelPreviousPerformRequests(withTarget: Debouncer.shared)
        Debouncer.shared.action = { [weak viewModel] in
            viewModel?.performTranslation()
        }
        Debouncer.shared.perform(#selector(Debouncer.fire), with: nil, afterDelay: 0.35)
    }

    private func copyToClipboard(_ str: String) {
        guard !str.isEmpty else { return }
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(str, forType: .string)
        ToastController.shared.show(
            message: "已复制到剪贴板",
            icon: "checkmark.circle.fill",
            tint: .systemGreen,
            duration: 1.5,
            position: .center
        )
    }
}

private final class Debouncer: NSObject {
    static let shared = Debouncer()
    var action: (() -> Void)?
    @objc func fire() {
        action?()
    }
}

// MARK: - Intercepting Text Editor (Enter to translate, Shift/Option+Enter for newline)

struct InterceptingTextEditor: NSViewRepresentable {
    @Binding var text: String
    var isEditable: Bool = true
    var onEnter: (() -> Void)? = nil

    func makeCoordinator() -> Coordinator {
        Coordinator(self)
    }

    func makeNSView(context: Context) -> NSScrollView {
        let scrollView = NSScrollView()
        scrollView.drawsBackground = false
        scrollView.borderType = .noBorder
        scrollView.hasVerticalScroller = true
        scrollView.hasHorizontalScroller = false
        scrollView.autohidesScrollers = true

        let textView = KeyInterceptingTextView(frame: NSRect(x: 0, y: 0, width: 440, height: 80))
        textView.minSize = NSSize(width: 0, height: 60)
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.textContainer?.containerSize = NSSize(width: 440, height: CGFloat.greatestFiniteMagnitude)
        textView.textContainer?.widthTracksTextView = true
        textView.font = NSFont.systemFont(ofSize: 14)
        textView.textColor = NSColor.labelColor
        textView.drawsBackground = false
        textView.isEditable = isEditable
        textView.isSelectable = true
        textView.allowsUndo = true
        textView.string = text
        textView.delegate = context.coordinator
        textView.onEnter = onEnter

        scrollView.documentView = textView
        return scrollView
    }

    func updateNSView(_ nsView: NSScrollView, context: Context) {
        context.coordinator.parent = self
        guard let textView = nsView.documentView as? KeyInterceptingTextView else { return }
        if textView.string != text {
            textView.string = text
        }
        textView.isEditable = isEditable
        textView.onEnter = onEnter
    }

    class Coordinator: NSObject, NSTextViewDelegate {
        var parent: InterceptingTextEditor

        init(_ parent: InterceptingTextEditor) {
            self.parent = parent
        }

        func textDidChange(_ notification: Notification) {
            guard let textView = notification.object as? NSTextView else { return }
            self.parent.text = textView.string
        }
    }
}

final class KeyInterceptingTextView: NSTextView {
    var onEnter: (() -> Void)?

    override var acceptsFirstResponder: Bool { true }

    override func keyDown(with event: NSEvent) {
        // Key code 36 is Return, 76 is Enter (keypad)
        if event.keyCode == 36 || event.keyCode == 76 {
            let modifiers = event.modifierFlags.intersection([.shift, .option, .command, .control])
            if modifiers.isEmpty {
                // Return / Enter -> Execute translation action immediately
                if let onEnter = onEnter {
                    onEnter()
                    return
                }
            } else if modifiers.contains(.shift) || modifiers.contains(.option) {
                // Shift+Enter or Option+Enter -> Insert newline
                insertNewlineIgnoringFieldEditor(nil)
                return
            }
        }
        super.keyDown(with: event)
    }
}
