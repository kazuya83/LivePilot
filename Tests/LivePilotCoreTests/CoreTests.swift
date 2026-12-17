import XCTest
@testable import LivePilotCore

final class CoreTests: XCTestCase {
    // MARK: ストリームの組み立て

    private func feed(_ lines: [String]) throws -> (MessageAssembler, [MessageAssembler.Update]) {
        let assembler = MessageAssembler()
        var updates: [MessageAssembler.Update] = []
        for line in lines {
            guard let event = SSE.json(fromLine: line) else { continue }
            updates.append(try assembler.consume(event))
        }
        return (assembler, updates)
    }

    func testAssemblesThinkingTextAndToolUse() throws {
        let (assembler, updates) = try feed([
            "event: message_start",
            #"data: {"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":10}}}"#,
            #"data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"#,
            #"data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"abc"}}"#,
            #"data: {"type":"content_block_stop","index":0}"#,
            #"data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}"#,
            #"data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"開き"}}"#,
            #"data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"ます"}}"#,
            #"data: {"type":"content_block_stop","index":1}"#,
            #"data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"left_click","toolset_name":"computer","input":{}}}"#,
            #"data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"coordinate\":"}}"#,
            #"data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"[120, 48]}"}}"#,
            #"data: {"type":"content_block_stop","index":2}"#,
            #"data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":30}}"#,
            #"data: {"type":"message_stop"}"#,
        ])
        XCTAssertEqual(assembler.stopReason, "tool_use")
        XCTAssertEqual(assembler.text, "開きます")
        XCTAssertEqual(assembler.content.count, 3)
        XCTAssertEqual(assembler.content[0]["signature"] as? String, "abc")
        let tool = assembler.content[2]
        XCTAssertEqual(tool["toolset_name"] as? String, "computer")
        XCTAssertEqual((tool["input"] as? [String: Any])?["coordinate"] as? [Int], [120, 48])
        XCTAssertEqual(assembler.usage["output_tokens"] as? Int, 30)

        let done = updates.compactMap { update -> Bool? in
            if case .blockDone(_, let valid) = update { return valid }
            return nil
        }
        XCTAssertEqual(done, [true, true, true])
    }

    func testEmptyAndBrokenToolInput() throws {
        let (assembler, updates) = try feed([
            #"data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"a","name":"screenshot","input":{}}}"#,
            #"data: {"type":"content_block_stop","index":0}"#,
            #"data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"b","name":"type","input":{}}}"#,
            #"data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"text\":\"abc"}}"#,
            #"data: {"type":"content_block_stop","index":1}"#,
        ])
        XCTAssertEqual(assembler.content.count, 2)
        let valid = updates.compactMap { update -> Bool? in
            if case .blockDone(_, let v) = update { return v }
            return nil
        }
        XCTAssertEqual(valid, [true, false])
    }

    func testStreamErrorThrows() {
        let assembler = MessageAssembler()
        let event = SSE.json(fromLine: #"data: {"type":"error","error":{"type":"overloaded_error","message":"busy"}}"#)!
        XCTAssertThrowsError(try assembler.consume(event))
    }

    func testIgnoresNonDataLines() {
        XCTAssertNil(SSE.json(fromLine: "event: ping"))
        XCTAssertNil(SSE.json(fromLine: ""))
        XCTAssertNotNil(SSE.json(fromLine: #"data:{"type":"ping"}"#))
    }

    // MARK: 発話の先読み

    func testSpeculatesThenCommitsSameText() {
        var tracker = UtteranceTracker(speculateAfter: 0.25, commitAfter: 0.7)
        XCTAssertEqual(tracker.partial("サファリを", at: 0), [])
        XCTAssertEqual(tracker.partial("サファリを開いて", at: 0.2), [])
        XCTAssertEqual(tracker.tick(at: 0.3), [])
        XCTAssertEqual(tracker.tick(at: 0.46), [.speculate("サファリを開いて")])
        XCTAssertEqual(tracker.tick(at: 0.6), [])
        XCTAssertEqual(tracker.tick(at: 0.91), [.commit("サファリを開いて")])
        XCTAssertEqual(tracker.tick(at: 2.0), [])
    }

    func testRevisesWhenSpeechContinues() {
        var tracker = UtteranceTracker(speculateAfter: 0.25, commitAfter: 0.7)
        _ = tracker.partial("メールを開いて", at: 0)
        XCTAssertEqual(tracker.tick(at: 0.3), [.speculate("メールを開いて")])
        XCTAssertEqual(tracker.partial("メールを開いて田中さんに", at: 0.4), [.revise])
        XCTAssertEqual(tracker.partial("メールを開いて田中さんに返信", at: 0.5), [])
        XCTAssertEqual(tracker.tick(at: 0.8), [.speculate("メールを開いて田中さんに返信")])
        XCTAssertEqual(tracker.tick(at: 1.25), [.commit("メールを開いて田中さんに返信")])
    }

    func testFinalizeAndShortText() {
        var tracker = UtteranceTracker()
        _ = tracker.partial("あ", at: 0)
        XCTAssertEqual(tracker.tick(at: 5), [])
        XCTAssertEqual(tracker.finalize(), [])
        _ = tracker.partial("閉じて", at: 6)
        XCTAssertEqual(tracker.finalize(), [.commit("閉じて")])
        XCTAssertEqual(tracker.currentText, "")
    }

    func testStopWords() {
        XCTAssertTrue(StopWords.isStopCommand("ストップ"))
        XCTAssertTrue(StopWords.isStopCommand("ちょっと止めて！"))
        XCTAssertTrue(StopWords.isStopCommand("Stop."))
        XCTAssertFalse(StopWords.isStopCommand("動画を止めてからメールを開いてください"))
        XCTAssertFalse(StopWords.isStopCommand("サファリを開いて"))
    }

    func testActivityLogKeepsRecent() {
        var log = ActivityLog(limit: 2)
        log.add("a"); log.add("b"); log.add("c")
        XCTAssertEqual(log.entries, ["b", "c"])
        XCTAssertEqual(log.rendered, "1. b\n2. c")
    }

    // MARK: Claude Code の返事から操作の行を取り出す

    func testActionLineParser() {
        var parser = ActionLineParser()
        var events = parser.feed("メモを開き")
        events += parser.feed("ます\n{\"action\":\"key\",")
        events += parser.feed("\"text\":\"cmd+space\"}\n```json\n{\"action\":\"type\",\"text\":\"a{b}\"}\n```\n")
        events += parser.feed("{\"action\":\"screenshot\"}")
        events += parser.flush()
        XCTAssertEqual(events, [
            .text("メモを開きます\n"),
            .action(id: "action_1", name: "key", raw: "{\"action\":\"key\",\"text\":\"cmd+space\"}"),
            .action(id: "action_2", name: "type", raw: "{\"action\":\"type\",\"text\":\"a{b}\"}"),
            .action(id: "action_3", name: "screenshot", raw: "{\"action\":\"screenshot\"}"),
        ])
    }

    func testActionLineParserBrokenLine() {
        var parser = ActionLineParser()
        let events = parser.feed("{\"action\":\"type\",\"text\":\"abc\n{\"note\":1}\n")
        XCTAssertEqual(events, [
            .action(id: "action_1", name: "unknown", raw: "{\"action\":\"type\",\"text\":\"abc"),
            .action(id: "action_2", name: "unknown", raw: "{"),
        ])
    }

    // MARK: 座標とキー

    func testFrameMapper() {
        let mapper = FrameMapper(screenWidth: 1920, screenHeight: 1080, maxLongEdge: 1440)
        XCTAssertEqual(mapper.frameWidth, 1440)
        XCTAssertEqual(mapper.frameHeight, 810)
        let p = mapper.toScreen(x: 720, y: 405)
        XCTAssertEqual(p.x, 960, accuracy: 0.01)
        XCTAssertEqual(p.y, 540, accuracy: 0.01)
        let edge = mapper.toScreen(x: 5000, y: -3)
        XCTAssertEqual(edge.x, 1919, accuracy: 0.01)
        XCTAssertEqual(edge.y, 0, accuracy: 0.01)
        let small = FrameMapper(screenWidth: 1280, screenHeight: 800, maxLongEdge: 1440)
        XCTAssertEqual(small.frameWidth, 1280)
        XCTAssertEqual(mapper.toFrame(x: 960, y: 540).x, 720)
    }

    func testKeyMap() {
        XCTAssertEqual(KeyMap.parse("cmd+shift+s"),
                       KeyCombo(keyCode: 1, flags: KeyMap.command | KeyMap.shift, modifierKeyCodes: [55, 56]))
        XCTAssertEqual(KeyMap.parse("Return")?.keyCode, 36)
        XCTAssertEqual(KeyMap.parse("super+space")?.flags, KeyMap.command)
        XCTAssertEqual(KeyMap.parse("ctrl+Tab")?.keyCode, 48)
        XCTAssertEqual(KeyMap.parse("shift"), KeyCombo(keyCode: nil, flags: KeyMap.shift, modifierKeyCodes: [56]))
        XCTAssertEqual(KeyMap.parse("cmd++")?.keyCode, 24)
        XCTAssertNil(KeyMap.parse("cmd+nosuchkey"))
        XCTAssertNil(KeyMap.parse("a+b"))
        XCTAssertEqual(KeyMap.modifierFlags("ctrl+shift"), KeyMap.control | KeyMap.shift)
        XCTAssertEqual(KeyMap.modifierFlags(nil), 0)
    }
}
