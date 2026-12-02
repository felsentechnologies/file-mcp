
func checkConcurrentProjects() throws {
    let captureDirectory = root.appendingPathComponent("project-origins", isDirectory: true)
    try FileManager.default.createDirectory(at: captureDirectory, withIntermediateDirectories: true)
    setenv("MCP_TEST_PROJECT_CAPTURE_DIR", captureDirectory.path, 1)
    let projects = (0..<10).map { _ in LocalMCPRuntime(profileDirectory: profileDirectory) }
    defer {
        projects.forEach { $0.shutdownImmediately() }
        unsetenv("MCP_TEST_PROJECT_CAPTURE_DIR")
    }
    let projectRoots = try projects.indices.map { index -> URL in
        let folder = root.appendingPathComponent("project-\(index)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "project-\(index)".write(to: folder.appendingPathComponent("identity.txt"), atomically: true, encoding: .utf8)
        projects[index].start(LocalMCPConfiguration(
            tunnelID: "tunnel_" + UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(),
            apiKey: "test-project-key", profile: "project-\(index)-\(profile)", port: 0,
            allowedDirectory: folder.path, healthAddress: "127.0.0.1:0", gitUserName: "", gitUserEmail: "", enableCommands: true))
        return folder
    }
    waitFor({ projects.allSatisfy { $0.state == .running } }, timeout: 20, label: "ten connected projects")
    let origins = try projects.indices.map { index -> (url: String, token: String) in
        let file = captureDirectory.appendingPathComponent("project-\(index)-\(profile)")
        let lines = try String(contentsOf: file, encoding: .utf8).split(separator: "\n").map(String.init)
        precondition(lines.count == 2 && (URL(string: lines[0])?.port ?? 0) > 0)
        return (lines[0], lines[1])
    }
    precondition(Set(origins.map { $0.url }).count == projects.count && Set(origins.map { $0.token }).count == projects.count)

    func call(_ index: Int, _ name: String, _ arguments: [String: Any]) throws -> [String: Any] {
        let params: [String: Any] = ["name": name, "arguments": arguments]
        let payload = try JSONSerialization.data(withJSONObject: ["jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": params])
        let origin = origins[index]
        let response = try ProcessRunner.run(executable: "/usr/bin/curl", arguments: ["--silent", "--show-error", "--fail", "--noproxy", "*",
            "-H", "Content-Type: application/json", "-H", "\(fileMCPLocalAuthHeaderName): \(origin.token)",
            "--data-binary", String(decoding: payload, as: UTF8.self), origin.url], timeoutSeconds: 8)
        precondition(response.exitCode == 0 && !response.timedOut)
        let envelope = try JSONSerialization.jsonObject(with: Data(response.stdout.utf8)) as? [String: Any]
        guard let result = envelope?["result"] as? [String: Any], result["isError"] as? Bool == false,
              let structured = result["structuredContent"] as? [String: Any] else {
            preconditionFailure("project tool call failed for \(name)")
        }
        return structured
    }

    let sessions = try projects.indices.map { index -> String in
        let result = try call(index, "start_command", ["request_id": "parallel", "timeout_seconds": 60,
            "command": "while [ ! -f release ]; do sleep 0.05; done; cat identity.txt"])
        precondition(result["state"] as? String == "running")
        return result["session_id"] as! String
    }
    projects[0].shutdownImmediately()
    precondition(projects[0].state == .stopped && projects.dropFirst().allSatisfy { $0.state == .running })
    for index in projects.indices.dropFirst() {
        try Data().write(to: projectRoots[index].appendingPathComponent("release"))
    }
    for index in projects.indices.dropFirst() {
        let deadline = Date().addingTimeInterval(8)
        var completed = false
        while Date() < deadline {
            let result = try call(index, "read_command_output", ["session_id": sessions[index]])
            if result["state"] as? String == "exited" {
                precondition(result["exit_code"] as? Int == 0 && result["output"] as? String == "project-\(index)")
                completed = true
                break
            }
            Thread.sleep(forTimeInterval: 0.05)
        }
        precondition(completed, "project command did not finish")
    }
    print("runtime-projects: ok (10 simultaneous shell sessions)")
}

try checkConcurrentProjects()
