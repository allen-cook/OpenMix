// OpenMix macOS Bluetooth LE bridge.
//
// A tiny CoreBluetooth helper app that exposes the GATT operations OpenMix.Board's DropMixBoard
// needs. The C# side listens on a Unix domain socket, launches this helper as a .app bundle
// (so macOS attributes Bluetooth permission to the helper's own Info.plist, however OpenMix
// itself was started) and exchanges one JSON object per line over the socket:
//
//   -> {"cmd":"scan","timeout":15,"rssiThreshold":-60,"ignoreRssi":false,"includeOta":false}
//   <- {"event":"scan_out_of_range","rssi":-75,"name":"DropMix ..."}
//   <- {"event":"found","id":"<peripheral-uuid>","name":"DropMix ...","rssi":-52} | {"event":"scan_timeout"} | {"event":"scan_failed","error":"..."}
//   -> {"cmd":"connect","id":"<peripheral-uuid>","timeout":12}
//   <- {"event":"notify","char":"data_tx","hex":"81..."}
//   <- {"event":"connected","id":"...","name":"...","firmware":"...","chars":{"req_op":8,...}} | {"event":"connect_failed","error":"..."}
//   <- {"event":"disconnected","id":"...","error":"..."}
//   -> {"cmd":"write","id":7,"char":"req_op","hex":"A39F..."}
//   <- {"event":"write_done","id":7,"ok":true} | {"event":"write_done","id":7,"ok":false,"error":"..."}
//   -> {"cmd":"read","id":8,"char":"battery"}
//   <- {"event":"read_done","id":8,"ok":true,"hex":"64"}
//   -> {"cmd":"disconnect"}
//   -> {"cmd":"scan_all","timeout":15}      (TestConsole --scan: list every advertiser)
//   <- {"event":"advertiser","id":"...","name":"...","rssi":-60,"board":true,"service":false} ... {"event":"scan_end","count":N}
//   -> {"cmd":"quit"} (or socket closed)
//
// Logging goes to {"event":"log","msg":"..."} so the C# driver can surface it through DropMixBoard.Log.

import Foundation
import CoreBluetooth

let cardServiceUUID = CBUUID(string: "0001CFD4-2730-4BB8-B160-502596E4C2FE")
let batteryServiceUUID = CBUUID(string: "180F")
let deviceInfoServiceUUID = CBUUID(string: "180A")
let batteryLevelUUID = CBUUID(string: "2A19")
let firmwareRevisionUUID = CBUUID(string: "2A26")
let namePrefix = "DropMix"
let otaName = "Dropmix OTA"

let cardChars: [(name: String, uuid: CBUUID)] = [
    ("req_op", CBUUID(string: "0002CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("data_tx", CBUUID(string: "0003CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("op_sts", CBUUID(string: "0004CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("btn_sts", CBUUID(string: "0005CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("imd_led", CBUUID(string: "0006CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("led_brt_seq", CBUUID(string: "0007CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("led_time", CBUUID(string: "0008CFD4-2730-4BB8-B160-502596E4C2FE")),
]
let cardCharNameByUUID: [CBUUID: String] = Dictionary(uniqueKeysWithValues: cardChars.map { ($0.uuid, $0.name) })
let notifyChars: Set<String> = ["data_tx", "op_sts", "btn_sts"]

func hexString(_ data: Data) -> String {
    data.map { String(format: "%02X", $0) }.joined()
}

func dataFromHex(_ hex: String) -> Data? {
    let chars = Array(hex.utf8)
    guard chars.count % 2 == 0 else { return nil }
    var out = Data(capacity: chars.count / 2)
    var i = 0
    while i < chars.count {
        guard let hi = hexNibble(chars[i]), let lo = hexNibble(chars[i + 1]) else { return nil }
        out.append(UInt8(hi << 4 | lo))
        i += 2
    }
    return out
}

func hexNibble(_ c: UInt8) -> UInt8? {
    switch c {
    case 48...57: return c - 48
    case 65...70: return c - 55
    case 97...102: return c - 87
    default: return nil
    }
}

enum ScanKind { case none, board, all }

final class BleHelper: NSObject, CBCentralManagerDelegate, CBPeripheralDelegate {
    var channel: FileHandle?
    var central: CBCentralManager?
    var centralState: CBManagerState = .unknown

    // scanning
    var scanKind: ScanKind = .none
    var scanTimer: DispatchWorkItem?
    var scanRssiThreshold = -60
    var scanIgnoreRssi = false
    var scanIncludeOta = false
    var lastOutOfRange: [String: Int] = [:]
    var seenAll: [String: String] = [:]          // id -> name (scan_all)
    var seenAllOrder: [String] = []
    var advertisers: [String: (name: String, rssi: Int, service: Bool)] = [:]

    // peripherals heard while scanning
    var peripherals: [String: CBPeripheral] = [:]
    var advNames: [String: String] = [:]

    // connection
    var current: CBPeripheral?
    var currentId = ""
    var currentName = ""
    var connecting = false
    var ready = false
    var intentionalDisconnect = false
    var connectTimer: DispatchWorkItem?
    var servicesPending = 0
    var setupPending: Set<String> = []
    var firmware: String?
    var charsByName: [String: CBCharacteristic] = [:]
    var charNamesByUUID: [CBUUID: String] = [:]   // includes battery / firmware aliases
    var writeQueues: [CBUUID: [(id: Int, data: Data)]] = [:]
    var readIds: [CBUUID: [Int]] = [:]

    // ---------------------------------------------------------------- output

    func emit(_ obj: [String: Any]) {
        guard let channel = channel,
              let d = try? JSONSerialization.data(withJSONObject: obj, options: []),
              let s = String(data: d, encoding: .utf8),
              let line = (s + "\n").data(using: .utf8) else { return }
        channel.write(line)
    }

    func log(_ msg: String) { emit(["event": "log", "msg": msg]) }

    func stateText(_ s: CBManagerState) -> String {
        switch s {
        case .poweredOff: return "Bluetooth is off"
        case .unauthorized: return "Bluetooth permission was denied"
        case .unsupported: return "Bluetooth LE is not supported on this Mac"
        case .resetting: return "Bluetooth is resetting"
        case .poweredOn: return "powered on"
        default: return "Bluetooth is not ready yet"
        }
    }

    func ensureCentral() {
        if central == nil {
            central = CBCentralManager(delegate: self, queue: .main, options: [CBCentralManagerOptionShowPowerAlertKey: false])
        }
    }

    func startCentralIfReady() {
        guard let c = central else { return }
        if c.state == .poweredOn { centralState = .poweredOn; startScanNow(); return }
        if c.state == .unknown { return }   // wait for the state callback (first launch: TCC prompt)
        centralState = c.state
        failScan(stateText(c.state))
    }

    // ---------------------------------------------------------------- commands

    func handle(line: String) {
        guard let data = line.data(using: .utf8),
              let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let cmd = obj["cmd"] as? String else {
            log("bad command: \(line)")
            return
        }
        switch cmd {
        case "scan": startBoardScan(obj)
        case "connect": startConnect(obj)
        case "write": writeChar(obj)
        case "read": readChar(obj)
        case "disconnect": closeConnection(intentional: true)
        case "scan_all": startListScan(obj)
        case "quit": shutdown()
        default: log("unknown command: \(cmd)")
        }
    }

    func shutdown() {
        if let p = current, connecting || ready { central?.cancelPeripheralConnection(p) }
        exit(0)
    }

    // ---------------------------------------------------------------- scanning

    func cancelScanTimer() {
        scanTimer?.cancel()
        scanTimer = nil
    }

    func finishBoardScan(found: Bool) {
        cancelScanTimer()
        if scanKind == .board { central?.stopScan() }
        scanKind = .none
        if !found { emit(["event": "scan_timeout"]) }
    }

    func failScan(_ error: String) {
        cancelScanTimer()
        if scanKind != .none { central?.stopScan() }
        scanKind = .none
        emit(["event": "scan_failed", "error": error])
    }

    func startBoardScan(_ args: [String: Any]) {
        cancelScanTimer()
        if scanKind != .none { central?.stopScan() }
        scanRssiThreshold = (args["rssiThreshold"] as? Int) ?? -60
        scanIgnoreRssi = (args["ignoreRssi"] as? Bool) ?? false
        scanIncludeOta = (args["includeOta"] as? Bool) ?? false
        lastOutOfRange.removeAll()
        let timeout = (args["timeout"] as? Double) ?? 15.0
        connecting = false
        ready = false
        current = nil
        scanKind = .board
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.scanKind == .board else { return }
            self.finishBoardScan(found: false)
        }
        scanTimer = item
        DispatchQueue.main.asyncAfter(deadline: .now() + timeout, execute: item)
        ensureCentral()
        startCentralIfReady()
    }

    func startScanNow() {
        guard let c = central, c.state == .poweredOn else { return }
        // No service filter: the board is matched by service UUID *or* name (as the Windows driver does, which
        // also lets OTA-mode boards be seen). Duplicates are on so a board heard too weakly can be picked up
        // once it is closer.
        c.scanForPeripherals(withServices: nil, options: [CBCentralManagerScanOptionAllowDuplicatesKey: true])
    }

    func startListScan(_ args: [String: Any]) {
        cancelScanTimer()
        if scanKind != .none { central?.stopScan() }
        seenAll.removeAll()
        seenAllOrder.removeAll()
        advertisers.removeAll()
        let timeout = (args["timeout"] as? Double) ?? 15.0
        scanKind = .all
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.scanKind == .all else { return }
            self.cancelScanTimer()
            self.central?.stopScan()
            self.scanKind = .none
            self.emit(["event": "scan_end", "count": self.seenAllOrder.count])
        }
        scanTimer = item
        DispatchQueue.main.asyncAfter(deadline: .now() + timeout, execute: item)
        ensureCentral()
        if let c = central {
            if c.state == .poweredOn {
                c.scanForPeripherals(withServices: nil, options: [CBCentralManagerScanOptionAllowDuplicatesKey: false])
            } else if c.state == .unknown {
                // startCentralIfReady starts a board-style scan; harmless, the delegate callback filters by scanKind
                startCentralIfReady()
            } else {
                failScan(stateText(c.state))
            }
        }
    }

    // ---------------------------------------------------------------- connecting

    func failConnect(_ error: String) {
        connectTimer?.cancel()
        connectTimer = nil
        if let p = current, connecting || ready {
            central?.cancelPeripheralConnection(p)
        }
        if connecting {
            connecting = false
            ready = false
            emit(["event": "connect_failed", "error": error])
        } else if ready {
            ready = false
            emit(["event": "disconnected", "id": currentId, "error": error])
        }
    }

    func startConnect(_ args: [String: Any]) {
        guard let id = args["id"] as? String, let p = peripherals[id] else {
            emit(["event": "connect_failed", "error": "unknown peripheral"])
            return
        }
        if scanKind != .none { cancelScanTimer(); central?.stopScan(); scanKind = .none }
        current = p
        currentId = id
        currentName = p.name ?? advNames[id] ?? ""
        connecting = true
        ready = false
        intentionalDisconnect = false
        servicesPending = 0
        setupPending.removeAll()
        firmware = nil
        charsByName.removeAll()
        charNamesByUUID.removeAll()
        writeQueues.removeAll()
        readIds.removeAll()
        p.delegate = self
        let timeout = (args["timeout"] as? Double) ?? 12.0
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.connecting else { return }
            self.log("timed out waiting for the board to become ready")
            self.failConnect("not ready within \(Int(timeout)) s")
        }
        connectTimer?.cancel()
        connectTimer = item
        DispatchQueue.main.asyncAfter(deadline: .now() + timeout, execute: item)
        ensureCentral()
        central?.connect(p, options: nil)
    }

    func closeConnection(intentional: Bool) {
        connectTimer?.cancel()
        connectTimer = nil
        intentionalDisconnect = intentional
        connecting = false
        ready = false
        if let p = current {
            central?.cancelPeripheralConnection(p)
        }
        current = nil
        charsByName.removeAll()
        writeQueues.removeAll()
        readIds.removeAll()
    }

    func finishConnect() {
        guard connecting else { return }
        connecting = false
        ready = true
        connectTimer?.cancel()
        connectTimer = nil
        var props: [String: Int] = [:]
        for (name, ch) in charsByName { props[name] = Int(ch.properties.rawValue) }
        emit([
            "event": "connected",
            "id": currentId,
            "name": current?.name ?? currentName,
            "firmware": firmware ?? "",
            "chars": props,
        ])
    }

    func checkSetupDone() {
        guard connecting, servicesPending == 0 else { return }
        if setupPending.isEmpty { finishConnect() }
    }

    // ---------------------------------------------------------------- writes / reads

    func writeChar(_ args: [String: Any]) {
        let id = (args["id"] as? Int) ?? 0
        let name = (args["char"] as? String) ?? ""
        guard let p = current, ready, let ch = charsByName[name] else {
            emit(["event": "write_done", "id": id, "ok": false, "error": "characteristic \(name) is not available"])
            return
        }
        guard let hex = args["hex"] as? String, let data = dataFromHex(hex) else {
            emit(["event": "write_done", "id": id, "ok": false, "error": "bad hex payload"])
            return
        }
        let withResponse = ch.properties.contains(.write)
        if withResponse {
            var q = writeQueues[ch.uuid] ?? []
            q.append((id, data))
            writeQueues[ch.uuid] = q
            if q.count == 1 { p.writeValue(data, for: ch, type: .withResponse) }
        } else {
            p.writeValue(data, for: ch, type: .withoutResponse)
            emit(["event": "write_done", "id": id, "ok": true])
        }
    }

    func readChar(_ args: [String: Any]) {
        let id = (args["id"] as? Int) ?? 0
        let name = (args["char"] as? String) ?? ""
        guard let p = current, ready, let ch = charsByName[name] else {
            emit(["event": "read_done", "id": id, "ok": false, "error": "characteristic \(name) is not available"])
            return
        }
        var q = readIds[ch.uuid] ?? []
        q.append(id)
        readIds[ch.uuid] = q
        if q.count == 1 { p.readValue(for: ch) }
    }

    // ---------------------------------------------------------------- CBCentralManagerDelegate

    func centralManagerDidUpdateState(_ central: CBCentralManager) {
        centralState = central.state
        switch central.state {
        case .poweredOn:
            if scanKind == .board { startScanNow() }
            else if scanKind == .all { central.scanForPeripherals(withServices: nil, options: [CBCentralManagerScanOptionAllowDuplicatesKey: false]) }
        case .unknown:
            break
        default:
            if scanKind != .none { failScan(stateText(central.state)) }
            if connecting { failConnect(stateText(central.state)) }
        }
    }

    func centralManager(_ central: CBCentralManager, didDiscover peripheral: CBPeripheral, advertisementData: [String: Any], rssi RSSI: NSNumber) {
        guard scanKind != .none else { return }
        let p = peripheral
        let id = p.identifier.uuidString
        let advName = advertisementData[CBAdvertisementDataLocalNameKey] as? String
        let name = (advName?.isEmpty == false ? advName! : (p.name ?? ""))
        let services = (advertisementData[CBAdvertisementDataServiceUUIDsKey] as? [CBUUID]) ?? []
        let overflow = (advertisementData[CBAdvertisementDataOverflowServiceUUIDsKey] as? [CBUUID]) ?? []
        let hasService = (services + overflow).contains(cardServiceUUID)
        let rssi = RSSI.intValue

        if scanKind == .all {
            if seenAll[id] != nil && ((seenAll[id]?.isEmpty == false) || name.isEmpty) { return }
            if name.isEmpty && !hasService { return }
            seenAll[id] = name
            if !seenAllOrder.contains(id) { seenAllOrder.append(id) }
            let board = hasService || name.lowercased().hasPrefix(namePrefix.lowercased())
            advertisers[id] = (name, rssi, hasService)
            emit(["event": "advertiser", "id": id, "name": name, "rssi": rssi, "board": board, "service": hasService])
            return
        }

        // scanKind == .board
        guard !connecting, !ready else { return }
        peripherals[id] = p
        if !name.isEmpty { advNames[id] = name }
        let knownName = name.isEmpty ? (advNames[id] ?? "") : name
        let nameOk = knownName.lowercased().hasPrefix(namePrefix.lowercased()) || (scanIncludeOta && knownName == otaName)
        guard hasService || nameOk else { return }
        let effectiveName = knownName.isEmpty ? "DropMix" : knownName

        if rssi != 127 && !scanIgnoreRssi && rssi < scanRssiThreshold {
            if lastOutOfRange[id] != rssi {
                lastOutOfRange[id] = rssi
                emit(["event": "scan_out_of_range", "rssi": rssi, "name": effectiveName])
            }
            return
        }

        cancelScanTimer()
        central.stopScan()
        scanKind = .none
        emit(["event": "found", "id": id, "name": effectiveName, "rssi": rssi])
    }

    func centralManager(_ central: CBCentralManager, didConnect peripheral: CBPeripheral) {
        guard peripheral.identifier.uuidString == currentId else { return }
        log("link connected")
        peripheral.discoverServices([cardServiceUUID, deviceInfoServiceUUID, batteryServiceUUID])
    }

    func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        failConnect(error?.localizedDescription ?? "connection failed")
    }

    func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        if intentionalDisconnect {
            intentionalDisconnect = false
            return
        }
        if connecting {
            failConnect(error?.localizedDescription ?? "disconnected while connecting")
        } else if ready {
            connectTimer?.cancel()
            ready = false
            emit(["event": "disconnected", "id": currentId, "error": error?.localizedDescription ?? ""])
        }
    }

    // ---------------------------------------------------------------- CBPeripheralDelegate

    func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, timestamp: CFAbsoluteTime, isReconnecting: Bool, error: Error?) {
        centralManager(central, didDisconnectPeripheral: peripheral, error: error)
    }

    func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?, timestamp: CFAbsoluteTime?) {
        centralManager(central, didFailToConnect: peripheral, error: error)
    }

    func peripheral(_ peripheral: CBPeripheral, didDiscoverServices error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        if let error = error {
            failConnect("service discovery failed: \(error.localizedDescription)")
            return
        }
        let found = peripheral.services ?? []
        var card: CBService?
        var sawInfo = false
        var sawBattery = false
        for s in found {
            if s.uuid == cardServiceUUID { card = s }
            else if s.uuid == deviceInfoServiceUUID { sawInfo = true }
            else if s.uuid == batteryServiceUUID { sawBattery = true }
        }
        guard let cardService = card else {
            failConnect("card service not found")
            return
        }
        servicesPending = 1 + (sawInfo ? 1 : 0) + (sawBattery ? 1 : 0)
        peripheral.discoverCharacteristics(cardChars.map { $0.uuid }, for: cardService)
        if sawInfo, let s = found.first(where: { $0.uuid == deviceInfoServiceUUID }) {
            peripheral.discoverCharacteristics([firmwareRevisionUUID], for: s)
        }
        if sawBattery, let s = found.first(where: { $0.uuid == batteryServiceUUID }) {
            peripheral.discoverCharacteristics([batteryLevelUUID], for: s)
        }
    }

    func peripheral(_ peripheral: CBPeripheral, didDiscoverCharacteristicsFor service: CBService, error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        if let error = error {
            log("discover characteristics (\(service.uuid.uuidString)) failed: \(error.localizedDescription)")
        }
        for ch in service.characteristics ?? [] {
            if service.uuid == cardServiceUUID {
                guard let name = cardCharNameByUUID[ch.uuid] else { continue }
                charsByName[name] = ch
                charNamesByUUID[ch.uuid] = name
                if notifyChars.contains(name) {
                    let canNotify = ch.properties.contains(.notify) || ch.properties.contains(.indicate)
                    if canNotify {
                        setupPending.insert("notify:" + name)
                        peripheral.setNotifyValue(true, for: ch)
                    } else {
                        log("\(name) does not support notify/indicate")
                    }
                }
            } else if service.uuid == deviceInfoServiceUUID && ch.uuid == firmwareRevisionUUID {
                charsByName["firmware"] = ch
                charNamesByUUID[ch.uuid] = "firmware"
                setupPending.insert("read:firmware")
                peripheral.readValue(for: ch)
            } else if service.uuid == batteryServiceUUID && ch.uuid == batteryLevelUUID {
                charsByName["battery"] = ch
                charNamesByUUID[ch.uuid] = "battery"
            }
        }
        servicesPending = max(0, servicesPending - 1)
        if servicesPending == 0 {
            if let error = error, service.uuid == cardServiceUUID {
                failConnect("characteristic discovery failed: \(error.localizedDescription)")
                return
            }
            if charsByName["req_op"] == nil || charsByName["data_tx"] == nil || charsByName["op_sts"] == nil {
                failConnect("required characteristics missing")
                return
            }
            checkSetupDone()
        }
    }

    func peripheral(_ peripheral: CBPeripheral, didUpdateNotificationStateFor characteristic: CBCharacteristic, error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        guard let name = charNamesByUUID[characteristic.uuid] else { return }
        if let error = error {
            log("subscribe \(name): \(error.localizedDescription)")
        }
        setupPending.remove("notify:" + name)
        checkSetupDone()
    }

    func peripheral(_ peripheral: CBPeripheral, didUpdateValueFor characteristic: CBCharacteristic, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        let name = charNamesByUUID[characteristic.uuid] ?? ""
        if name == "firmware" {
            if let error = error {
                log("read firmware: \(error.localizedDescription)")
            } else if let value = characteristic.value, let s = String(data: value, encoding: .utf8) {
                firmware = s.trimmingCharacters(in: CharacterSet(charactersIn: "\0"))
            }
            setupPending.remove("read:firmware")
            checkSetupDone()
            return
        }
        if name == "battery" {
            var q = readIds[characteristic.uuid] ?? []
            if !q.isEmpty {
                let id = q.removeFirst()
                readIds[characteristic.uuid] = q
                if let error = error {
                    emit(["event": "read_done", "id": id, "ok": false, "error": error.localizedDescription])
                } else {
                    emit(["event": "read_done", "id": id, "ok": true, "hex": hexString(characteristic.value ?? Data())])
                }
                if !q.isEmpty { peripheral.readValue(for: characteristic) }
            }
            return
        }
        if notifyChars.contains(name) {
            if let error = error {
                log("rx \(name) error: \(error.localizedDescription)")
                return
            }
            emit(["event": "notify", "char": name, "hex": hexString(characteristic.value ?? Data())])
        }
    }

    func peripheral(_ peripheral: CBPeripheral, didWriteValueFor characteristic: CBCharacteristic, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        var q = writeQueues[characteristic.uuid] ?? []
        guard !q.isEmpty else { return }
        let (id, _) = q.removeFirst()
        writeQueues[characteristic.uuid] = q
        if let error = error {
            emit(["event": "write_done", "id": id, "ok": false, "error": error.localizedDescription])
        } else {
            emit(["event": "write_done", "id": id, "ok": true])
        }
        // CoreBluetooth allows one outstanding with-response write per characteristic; send the next queued one.
        if let next = q.first {
            peripheral.writeValue(next.data, for: characteristic, type: .withResponse)
        }
    }
}

// ---------------------------------------------------------------- main

func connectUnixSocket(_ path: String, timeout: TimeInterval) -> Int32 {
    let deadline = Date().addingTimeInterval(timeout)
    let pathBytes = Array(path.utf8)
    let maxLen = MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1
    guard pathBytes.count <= maxLen else { return -1 }
    while true {
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        if fd >= 0 {
            var addr = sockaddr_un()
            addr.sun_family = sa_family_t(AF_UNIX)
            addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
            withUnsafeMutableBytes(of: &addr.sun_path) { raw in
                for (i, b) in pathBytes.enumerated() { raw[i] = b }
                raw[pathBytes.count] = 0
            }
            let rc = withUnsafePointer(to: &addr) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size)) }
            }
            if rc == 0 { return fd }
            close(fd)
        }
        if Date() >= deadline { return -1 }
        usleep(50_000)
    }
}

let args = CommandLine.arguments
guard args.count >= 2 else {
    FileHandle.standardError.write("usage: ble-helper <socket-path>\n".data(using: .utf8)!)
    exit(2)
}
let sockFd = connectUnixSocket(args[1], timeout: 5.0)
guard sockFd >= 0 else {
    FileHandle.standardError.write("ble-helper: couldn't connect to \(args[1])\n".data(using: .utf8)!)
    exit(3)
}
let channel = FileHandle(fileDescriptor: sockFd, closeOnDealloc: true)
let helper = BleHelper()
helper.channel = channel

var readBuffer = Data()
channel.readabilityHandler = { fh in
    let d = fh.availableData
    if d.isEmpty {
        fh.readabilityHandler = nil
        DispatchQueue.main.async { helper.shutdown() }
        return
    }
    readBuffer.append(d)
    while let nl = readBuffer.firstIndex(of: 0x0A) {
        let lineData = readBuffer.subdata(in: readBuffer.startIndex..<nl)
        readBuffer.removeSubrange(readBuffer.startIndex...nl)
        if let line = String(data: lineData, encoding: .utf8) {
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { DispatchQueue.main.async { helper.handle(line: trimmed) } }
        }
    }
}

RunLoop.main.run()
