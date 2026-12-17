import AppKit
import ApplicationServices

let pid = pid_t(CommandLine.arguments[1])!
guard AXIsProcessTrusted(), let process = NSRunningApplication(processIdentifier: pid),
  process.bundleIdentifier?.hasPrefix("app.pacanido.editor.fixture.") == true
else { exit(2) }
let resources = Bundle(url: process.bundleURL!)!
let languages = resources.localizations.compactMap { language in
  resources.url(forResource: language, withExtension: "lproj").flatMap(Bundle.init(url:))
}
func localized(_ key: String) -> [String] {
  [key] + languages.map { $0.localizedString(forKey: key, value: key, table: nil) }
}
let app = AXUIElementCreateApplication(pid)
AXUIElementSetMessagingTimeout(app, 3)
func attr(_ item: AXUIElement, _ key: String) -> AnyObject? {
  var value: CFTypeRef?
  AXUIElementCopyAttributeValue(item, key as CFString, &value)
  return value
}
func text(_ item: AXUIElement, _ key: String) -> String { attr(item, key) as? String ?? "" }
func tree(_ item: AXUIElement, depth: Int = 0) -> [AXUIElement] {
  if depth > 25 { return [] }
  let children = attr(item, "AXChildren") as? [AXUIElement] ?? []
  return [item] + children.flatMap { tree($0, depth: depth + 1) }
}
func labels(_ item: AXUIElement) -> [String] {
  ["AXTitle", "AXDescription", "AXPlaceholderValue", "AXIdentifier"].map { text(item, $0) }
}
func windowControls() -> [AXUIElement] {
  let windows = attr(app, "AXWindows") as? [AXUIElement] ?? []
  let sheets = windows.flatMap { attr($0, "AXSheets") as? [AXUIElement] ?? [] }
  return (sheets + windows).flatMap { tree($0) }
}
func find(_ role: String, _ name: String) -> AXUIElement {
  let names = localized(name)
  for _ in 0..<50 {
    let elements =
      role == "AXMenuItem"
      ? tree(app) : windowControls()
    for item in elements where text(item, "AXRole") == role {
      var values = labels(item)
      if role == "AXStaticText" || role == "AXPopUpButton" { values.append(text(item, "AXValue")) }
      if values.contains(where: { value in
        names.contains { name == "Save" ? value == $0 : value.hasPrefix($0) }
      }) { return item }
    }
    usleep(150000)
  }
  print("Missing", role, name)
  let controls = windowControls()
  print("Sheets", controls.filter { text($0, "AXRole") == "AXSheet" }.count)
  for key in ["My contributions", "Done", "share.key", "share.verify", "binding.mode", "Cancel", "Save",
    "Review the library connection first.", "Smart Collection", "Keep your changes?", "Discard",
    "Save as Smart Collection…", "Filter by metadata…", "OK", "Library and sync"] {
    if controls.contains(where: { !Set(labels($0)).isDisjoint(with: localized(key)) }) {
      print("Visible", key)
    }
  }
  exit(3)
}
func press(_ role: String, _ name: String) {
  guard AXUIElementPerformAction(find(role, name), "AXPress" as CFString) == .success else {
    print("Cannot press", name)
    exit(4)
  }
  usleep(400000)
}
func fill(_ name: String, _ value: String) {
  let field = find("AXTextField", name)
  AXUIElementSetAttributeValue(field, "AXFocused" as CFString, kCFBooleanTrue)
  guard AXUIElementSetAttributeValue(field, "AXValue" as CFString, value as CFString) == .success
  else { exit(5) }
  usleep(200000)
}
func editAndFind(_ section: String, _ id: String, _ alias: String) {
  let video = section == "videos"
  let item = (video ? "video." : "record.") + id
  let key = video ? "inspector.alternativeTitles." : "inspector.alternativeNames."
  print("Editing", section)
  press("AXButton", "sidebar." + section)
  press("AXButton", item)
  press("AXButton", key + "add")
  fill(key + "0", alias)
  press("AXButton", "Save")
  sleep(1)
  fill("Search", "UnmatchedFixtureQuery")
  usleep(500000)
  let windows = attr(app, "AXWindows") as? [AXUIElement] ?? []
  guard !windows.isEmpty,
    !windows.flatMap({ tree($0) }).contains(where: { text($0, "AXIdentifier") == item })
  else { exit(8) }
  fill("Search", alias)
  _ = find("AXButton", item)
  if credentials["transition"] != nil {
    sleep(1)
    press("AXButton", "Clear search")
    sleep(1)
    guard text(find("AXTextField", "Search"), "AXValue").isEmpty else { exit(11) }
    let sheets = windowControls().filter { text($0, "AXRole") == "AXSheet" }
    for sheet in sheets.prefix(1) {
      let buttons = tree(sheet).filter { text($0, "AXRole") == "AXButton" }
      let button = { (name: String) in
        buttons.first { !Set(labels($0)).isDisjoint(with: localized(name)) }
      }
      guard button("Discard") != nil, let cancel = button("Cancel") else { exit(14) }
      print("Unsaved changes prompt after search", section)
      guard AXUIElementPerformAction(cancel, "AXPress" as CFString) == .success else { exit(15) }
      sleep(1)
    }
  } else {
    fill("Search", "")
  }
}

let credentials = try JSONDecoder().decode(
  [String: String].self, from: FileHandle.standardInput.readDataToEndOfFile())
guard credentials["server"]!.hasPrefix("http://127.0.0.1:") else { exit(6) }
let action = CommandLine.arguments[2]
if action == "start" {
  process.activate(options: [])
  press("AXButton", "Connect to Server…")
  fill("Server address", credentials["server"]!)
  press("AXCheckBox", "Allow unencrypted HTTP for this server")
  press("AXButton", "Verify Server")
  fill("Administrator", credentials["username"]!)
  fill("Password or saved session", credentials["password"]!)
  press("AXCheckBox", "Remember session in Keychain")
  press("AXButton", "Sign In")
  sleep(1)
  if let title = credentials["legacyTitle"] {
    press("AXButton", "video." + credentials["video"]!)
    let windows = attr(app, "AXWindows") as? [AXUIElement] ?? []
    let controls = windows.flatMap { tree($0) }
    let unsupported = ["library.metashare", "inspector.metashare", "inspector.alternativeTitles.add"]
    guard !controls.contains(where: { unsupported.contains(text($0, "AXIdentifier")) }),
      let field = controls.first(where: { text($0, "AXIdentifier") == "inspector.title" })
    else { exit(9) }
    AXUIElementSetAttributeValue(field, "AXFocused" as CFString, kCFBooleanTrue)
    guard AXUIElementSetAttributeValue(field, "AXValue" as CFString, title as CFString) == .success
    else { exit(10) }
    usleep(300000)
    press("AXButton", "Save")
    exit(0)
  }
  press("AXMenuItem", "Metashare…")
  press("AXRadioButton", "Metashare")
  press("AXPopUpButton", "Choose a connection")
  press("AXMenuItem", "Joint ·")
  press("AXButton", "Preview changes")
  _ = find("AXButton", "Confirm library mode")
  press("AXButton", "Cancel")
  press("AXButton", "Preview changes")
  press("AXButton", "Confirm library mode")

  sleep(1)
  press("AXButton", "Done")
  if credentials["person"] != nil {
    editAndFind("people", credentials["person"]!, "Pilot")
    editAndFind("studios", credentials["studio"]!, "Lighthouse")
    editAndFind("videos", credentials["video"]!, "Anchorage")
    exit(0)
  }
}
if action == "start" || action == "contribute" {
  press("AXButton", "video." + credentials["video"]!)
  if credentials["transition"] != nil {
    let row = find("AXButton", "video." + credentials["video"]!)
    let inspector = find("AXButton", "inspector.metashare")
    guard let window = attr(row, "AXWindow"), let panel = attr(inspector, "AXWindow"),
      CFEqual(window, panel), attr(inspector, "AXEnabled") as? Bool == true
    else { print("Selection or inspector unavailable"); exit(12) }
    let controls = (attr(app, "AXWindows") as? [AXUIElement] ?? []).flatMap { tree($0) }
    guard controls.contains(where: {
      text($0, "AXIdentifier") == "inspector.title" && text($0, "AXValue") == "Harbor"
    }) else { print("Unexpected inspector title"); exit(13) }
    print("Selected video and inspector verified in the same window")
    print("Revert enabled", attr(find("AXButton", "inspector.revert"), "AXEnabled") as? Bool == true)
  }
  press("AXMenuItem", "Metashare…")
  press("AXRadioButton", "My contributions")
  fill("share.key", credentials["key"]!)
  press("AXButton", "share.verify")
  press("AXButton", "share.prepare")
  press("AXButton", "share.validate")
  press("AXButton", "share.submit")
  let submit = tree(app).filter {
    text($0, "AXRole") == "AXButton"
      && !Set(labels($0)).isDisjoint(with: localized("Submit to Metashare"))
      && !labels($0).contains("share.submit")
  }
  guard submit.count == 1, AXUIElementPerformAction(submit[0], "AXPress" as CFString) == .success
  else { exit(7) }
  _ = find("AXButton", "share.follow")
} else {
  press("AXButton", "share.follow")
  _ = find("AXStaticText", action == "changes" ? "Correction requested" : "Approved")
  if action == "approved" { press("AXButton", "Disconnect") }
}
