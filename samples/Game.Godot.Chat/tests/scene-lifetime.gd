extends SceneTree

# Run in a headless copy of the sample with a local Chat server.
func _initialize():
    call_deferred("run")

func login(player):
    var scene = load("res://Login.tscn").instantiate()
    if OS.has_environment("LAKONA_CHAT_PORT"):
        scene.set("_serverPort", int(OS.get_environment("LAKONA_CHAT_PORT")))
    root.add_child(scene)
    current_scene = scene
    scene.get_node("%NameField").text = player
    scene.get_node("%ConnectButton").emit_signal("pressed")
    return scene

func run():
    var abandoned = login("BeforeExit")
    root.remove_child(abandoned)
    abandoned.free()
    current_scene = null
    login("AfterExit")
    var sent = false
    var started = Time.get_ticks_msec()
    while Time.get_ticks_msec() - started < 10000:
        await process_frame
        if current_scene == null or current_scene.scene_file_path != "res://Chat.tscn":
            continue
        if current_scene.get_node("%SendButton").disabled:
            continue
        if not sent:
            sent = true
            current_scene.get_node("%MessageField").text = "hello"
            current_scene.get_node("%SendButton").emit_signal("pressed")
            continue
        if not "[AfterExit]: hello" in current_scene.get_node("%MessageLog").get_parsed_text():
            continue
        current_scene.get_node("%MessageField").text = "in flight"
        current_scene.get_node("%SendButton").emit_signal("pressed")
        current_scene.queue_free()
        await process_frame
        await process_frame
        var empty = load("res://Chat.tscn").instantiate()
        root.add_child(empty)
        current_scene = empty
        await process_frame
        if not empty.get_node("%SendButton").disabled or not "Session expired" in empty.get_node("%MessageLog").get_parsed_text():
            push_error("A scene without a handoff consumed an earlier login.")
            quit(1)
            return
        print("Login exit, scene handoff, send and expired re-entry passed.")
        quit(0)
        return
    push_error("Chat did not become ready.")
    quit(1)
