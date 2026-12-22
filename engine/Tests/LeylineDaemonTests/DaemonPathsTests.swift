// SPDX-License-Identifier: GPL-3.0-or-later

// The paths `leylined` finds without help from its launch agent, whose ProgramArguments cannot
// expand `~` or name the bundle's directory: the bundle's decoders and the log file.

import EngineCore
import Foundation
@testable import LeylineServer
import XCTest

final class DaemonPathsTests: XCTestCase {
    /// The decoders an app bundle carries are searched last, so a plugin the user installed in a
    /// configured or default directory shadows the bundled one. Windows has no bundle: they lie
    /// beside leylined.exe.
    func testBundledDecodersAreSearchedAfterTheConfiguredAndDefaultDirectories() {
        let path = decoderSearchPath(configured: ["/configured"],
                                     executablePath: "/Applications/Leyline.app/Contents/Helpers/leylined")
        XCTAssertEqual(path.first, "/configured")
        #if os(Windows)
        XCTAssertEqual(path.last, "/Applications/Leyline.app/Contents/Helpers/decoders")
        #else
        XCTAssertEqual(path.last, "/Applications/Leyline.app/Contents/Resources/decoders")
        #endif
        guard let defaultIndex = path.firstIndex(of: defaultDecodersPath()) else {
            return XCTFail("the default decoders directory is missing from \(path)")
        }
        XCTAssertEqual(defaultIndex, path.count - 2)
    }

    func testNoExecutablePathAddsNoBundledDirectory() {
        let path = decoderSearchPath(configured: [], executablePath: nil)
        XCTAssertEqual(path.last, defaultDecodersPath())
    }

    /// The bundle's layout: the manifest in `Contents/Resources/decoders/<name>/`, its bare
    /// executable name beside `leylined` in `Contents/Helpers`, which holds code only. On Windows
    /// the manifests are in the same directory as the programs.
    func testRegistryRunsABundledPluginFromTheHelpersDirectory() throws {
        let contents = try makeTempDir("contents")
        defer { try? FileManager.default.removeItem(atPath: contents) }
        let helpers = contents + "/Helpers"
        #if os(Windows)
        let decoders = helpers + "/decoders"
        #else
        let decoders = contents + "/Resources/decoders"
        #endif
        try FileManager.default.createDirectory(atPath: helpers, withIntermediateDirectories: true)
        let program = helpers + "/leydec-bundled" + OSProcess.executableSuffix
        try FileManager.default.copyItem(atPath: fakeDecoderPath(), toPath: program)
        let path = decoderSearchPath(configured: [], executablePath: helpers + "/leylined")
        try FileManager.default.createDirectory(atPath: decoders, withIntermediateDirectories: true)
        try writeFakePlugin(in: decoders, name: "bundled-only",
                            executable: "leydec-bundled")
        let found = DecoderRegistry(searchPath: path, programDirectories: [helpers]).find("bundled-only")
        XCTAssertEqual(found?.directory, decoders + "/bundled-only")
        XCTAssertEqual(found?.executablePath, program)
        XCTAssertNil(DecoderRegistry(searchPath: path, programDirectories: []).find("bundled-only"),
                     "without the program directory the bare name resolves nowhere")
    }

    /// The running executable resolves to a real file with no symlink left in its path, so a
    /// `leylined` reached through a link looks beside the file it links to.
    func testCurrentExecutablePathIsResolved() throws {
        let path = try XCTUnwrap(currentExecutablePath())
        XCTAssertTrue(OSProcess.isAbsolute(path), path)
        #if os(Windows)
        // Windows goes by the file name's ending, and a test program's is .xctest.
        XCTAssertTrue(FileManager.default.fileExists(atPath: path), path)
        #else
        XCTAssertTrue(FileManager.default.isExecutableFile(atPath: path), path)
        #endif
        XCTAssertEqual(URL(fileURLWithPath: path).resolvingSymlinksInPath().path, path.replacingOccurrences(of: "\\", with: "/"))
    }

    func testOnlyALeadingTildeSlashIsTheHomeDirectory() {
        XCTAssertEqual(expandingTilde("~/Library/Logs/Leyline/leylined.log", home: "/Users/a"),
                       "/Users/a/Library/Logs/Leyline/leylined.log")
        XCTAssertEqual(expandingTilde("~/x", home: "/Users/a/"), "/Users/a/x")
        XCTAssertEqual(expandingTilde("/tmp/~/x", home: "/Users/a"), "/tmp/~/x")
        XCTAssertEqual(expandingTilde("~other/x", home: "/Users/a"), "~other/x")
        XCTAssertEqual(expandingTilde("relative.log", home: "/Users/a"), "relative.log")
    }

    private func append(_ text: String, to fd: Int32) -> Bool {
        Array(text.utf8).withUnsafeBytes { OSFile.writeAll(fd, $0) }
    }

    /// `--log-file` creates the directory, and each start appends to what earlier runs wrote.
    func testLogFileIsCreatedWithItsDirectoryAndAppendedTo() throws {
        let root = try makeTempDir("logfile")
        defer { try? FileManager.default.removeItem(atPath: root) }
        let log = root + "/Logs/Leyline/leylined.log"
        // A spare descriptor stands in for standard output and error, which the test runner keeps.
        let spare = dup(2)
        XCTAssertGreaterThanOrEqual(spare, 0)
        defer { OSFile.close(spare) }

        try appendOutput(toLogFile: log, descriptors: [spare])
        XCTAssertTrue(append("first run\n", to: spare))
        try appendOutput(toLogFile: log, descriptors: [spare])
        XCTAssertTrue(append("second run\n", to: spare))

        XCTAssertEqual(try String(contentsOfFile: log, encoding: .utf8), "first run\nsecond run\n")
    }

    func testALogFileThatCannotBeCreatedSaysWhere() throws {
        let root = try makeTempDir("logfile-blocked")
        defer { try? FileManager.default.removeItem(atPath: root) }
        // A file where the log's directory should be.
        FileManager.default.createFile(atPath: root + "/Logs", contents: Data())
        let spare = dup(2)
        defer { OSFile.close(spare) }
        XCTAssertThrowsError(try appendOutput(toLogFile: root + "/Logs/leylined.log", descriptors: [spare])) { error in
            XCTAssertTrue(String(describing: error).contains(root + "/Logs/leylined.log"), "\(error)")
        }
    }
}
