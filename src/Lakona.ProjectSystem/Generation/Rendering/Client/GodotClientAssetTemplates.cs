namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class GodotClientAssetTemplates
{
    public const string GameClientUid = "uid://bgameclient001";
    public const string GameSceneScriptUid = "uid://bgamescene0001";

    public static string RenderUid(string uid) => uid;

    public static string RenderGameScene()
    {
        return $$"""
        [gd_scene load_steps=3 format=3]

        [ext_resource type="Script" path="res://Scripts/Game/GameScene.cs" id="1_game"]
        [ext_resource type="Theme" path="res://Theme/LakonaTheme.tres" id="2_theme"]

        [node name="Game" type="Control"]
        layout_mode = 3
        anchors_preset = 15
        anchor_right = 1.0
        anchor_bottom = 1.0
        grow_horizontal = 2
        grow_vertical = 2
        mouse_filter = 2
        script = ExtResource("1_game")

        [node name="Ui" type="Control" parent="."]
        layout_mode = 3
        anchors_preset = 15
        anchor_right = 1.0
        anchor_bottom = 1.0
        grow_horizontal = 2
        grow_vertical = 2
        mouse_filter = 2
        theme = ExtResource("2_theme")

        [node name="LoginPanel" type="Control" parent="Ui"]
        layout_mode = 1
        anchor_left = 0.08
        anchor_top = 0.5
        anchor_right = 0.08
        anchor_bottom = 0.5
        offset_top = -130.0
        offset_right = 316.0
        offset_bottom = 130.0

        [node name="VBox" type="VBoxContainer" parent="Ui/LoginPanel"]
        layout_mode = 1
        anchor_right = 1.0
        anchor_bottom = 1.0
        theme_override_constants/separation = 0
        alignment = 1

        [node name="Brand" type="Label" parent="Ui/LoginPanel/VBox"]
        layout_mode = 2
        theme_override_colors/font_color = Color(0.35, 0.965, 0.77, 1)
        theme_override_font_sizes/font_size = 16
        text = "┃  L A K O N A"

        [node name="Title" type="Label" parent="Ui/LoginPanel/VBox"]
        layout_mode = 2
        theme_type_variation = &"ArenaTitle"
        theme_override_font_sizes/font_size = 76
        text = "ARENA"

        [node name="Controls" type="Label" parent="Ui/LoginPanel/VBox"]
        layout_mode = 2
        theme_override_colors/font_color = Color(0.61, 0.71, 0.79, 1)
        theme_override_font_sizes/font_size = 12
        text = "WASD   /   MOVE        +        AUTO FIRE"

        [node name="Callsign" type="Label" parent="Ui/LoginPanel/VBox"]
        custom_minimum_size = Vector2(0, 46)
        layout_mode = 2
        theme_override_font_sizes/font_size = 12
        text = "CALLSIGN"
        vertical_alignment = 2

        [node name="Action" type="HBoxContainer" parent="Ui/LoginPanel/VBox"]
        custom_minimum_size = Vector2(0, 52)
        layout_mode = 2
        theme_override_constants/separation = 8

        [node name="Name" type="LineEdit" parent="Ui/LoginPanel/VBox/Action"]
        custom_minimum_size = Vector2(0, 44)
        layout_mode = 2
        size_flags_horizontal = 3
        size_flags_vertical = 8
        theme_type_variation = &"ArenaInput"
        max_length = 20

        [node name="Play" type="Button" parent="Ui/LoginPanel/VBox/Action"]
        custom_minimum_size = Vector2(112, 44)
        layout_mode = 2
        size_flags_vertical = 8
        theme_type_variation = &"ArenaButton"
        text = "PLAY"
        clip_text = true

        [node name="Status" type="Label" parent="Ui/LoginPanel/VBox"]
        custom_minimum_size = Vector2(0, 42)
        layout_mode = 2
        theme_override_colors/font_color = Color(1, 0.6, 0.55, 1)
        theme_override_font_sizes/font_size = 13
        autowrap_mode = 3
        max_lines_visible = 2
        vertical_alignment = 1

        [node name="Hud" type="PanelContainer" parent="Ui"]
        visible = false
        layout_mode = 1
        anchor_right = 1.0
        offset_bottom = 38.0
        mouse_filter = 2
        theme_type_variation = &"ArenaHud"

        [node name="HBox" type="HBoxContainer" parent="Ui/Hud"]
        layout_mode = 2
        theme_override_constants/separation = 10

        [node name="Marker" type="ColorRect" parent="Ui/Hud/HBox"]
        custom_minimum_size = Vector2(9, 9)
        size_flags_vertical = 4
        layout_mode = 2

        [node name="Player" type="Label" parent="Ui/Hud/HBox"]
        layout_mode = 2
        size_flags_horizontal = 3
        clip_text = true
        text_overrun_behavior = 3

        [node name="HealthBar" type="ProgressBar" parent="Ui/Hud/HBox"]
        custom_minimum_size = Vector2(40, 6)
        layout_mode = 2
        size_flags_horizontal = 3
        size_flags_vertical = 4
        theme_type_variation = &"ArenaHealth"
        show_percentage = false

        [node name="Health" type="Label" parent="Ui/Hud/HBox"]
        custom_minimum_size = Vector2(92, 0)
        layout_mode = 2
        theme_override_font_sizes/font_size = 12

        [node name="Score" type="Label" parent="Ui/Hud/HBox"]
        layout_mode = 2
        size_flags_horizontal = 3
        theme_override_colors/font_color = Color(0.35, 0.965, 0.77, 1)
        horizontal_alignment = 2
        """;
    }

    public static string RenderTheme()
    {
        return """
        [gd_resource type="Theme" load_steps=9 format=3]

        [sub_resource type="StyleBoxFlat" id="Field"]
        bg_color = Color(0.086, 0.141, 0.208, 1)
        border_width_left = 1
        border_width_top = 1
        border_width_right = 1
        border_width_bottom = 1
        border_color = Color(0.25, 0.34, 0.43, 1)
        content_margin_left = 12.0
        content_margin_right = 12.0
        corner_radius_top_left = 5
        corner_radius_top_right = 5
        corner_radius_bottom_left = 5
        corner_radius_bottom_right = 5

        [sub_resource type="StyleBoxFlat" id="Focus"]
        draw_center = false
        border_width_left = 1
        border_width_top = 1
        border_width_right = 1
        border_width_bottom = 1
        border_color = Color(0.35, 0.965, 0.77, 1)
        corner_radius_top_left = 5
        corner_radius_top_right = 5
        corner_radius_bottom_left = 5
        corner_radius_bottom_right = 5

        [sub_resource type="StyleBoxFlat" id="Play"]
        bg_color = Color(0.35, 0.965, 0.77, 1)
        corner_radius_top_left = 5
        corner_radius_top_right = 5
        corner_radius_bottom_left = 5
        corner_radius_bottom_right = 5

        [sub_resource type="StyleBoxFlat" id="Hover"]
        bg_color = Color(0.59, 1, 0.88, 1)
        corner_radius_top_left = 5
        corner_radius_top_right = 5
        corner_radius_bottom_left = 5
        corner_radius_bottom_right = 5

        [sub_resource type="StyleBoxFlat" id="Hud"]
        bg_color = Color(0.063, 0.106, 0.165, 1)
        border_width_bottom = 1
        border_color = Color(0.15, 0.23, 0.31, 1)
        content_margin_left = 14.0
        content_margin_right = 14.0

        [sub_resource type="StyleBoxFlat" id="Track"]
        bg_color = Color(0.17, 0.24, 0.32, 1)

        [sub_resource type="StyleBoxFlat" id="Fill"]
        bg_color = Color(0.35, 0.965, 0.77, 1)

        [sub_resource type="SystemFont" id="Display"]
        font_names = PackedStringArray("Arial Black", "Arial", "DejaVu Sans")
        font_weight = 900
        font_italic = true

        [resource]
        ArenaTitle/base_type = "Label"
        ArenaTitle/fonts/font = SubResource("Display")
        default_font_size = 14
        Label/colors/font_color = Color(0.94, 0.96, 1, 1)
        ArenaInput/base_type = "LineEdit"
        ArenaInput/colors/font_color = Color(0.94, 0.96, 1, 1)
        ArenaInput/font_sizes/font_size = 17
        ArenaInput/styles/normal = SubResource("Field")
        ArenaInput/styles/focus = SubResource("Focus")
        ArenaButton/base_type = "Button"
        ArenaButton/colors/font_color = Color(0.027, 0.114, 0.12, 1)
        ArenaButton/colors/font_hover_color = Color(0.027, 0.114, 0.12, 1)
        ArenaButton/colors/font_pressed_color = Color(0.027, 0.114, 0.12, 1)
        ArenaButton/colors/font_disabled_color = Color(0.027, 0.114, 0.12, 1)
        ArenaButton/font_sizes/font_size = 14
        ArenaButton/styles/normal = SubResource("Play")
        ArenaButton/styles/hover = SubResource("Hover")
        ArenaButton/styles/pressed = SubResource("Play")
        ArenaButton/styles/disabled = SubResource("Play")
        ArenaHud/base_type = "PanelContainer"
        ArenaHud/styles/panel = SubResource("Hud")
        ArenaHealth/base_type = "ProgressBar"
        ArenaHealth/styles/background = SubResource("Track")
        ArenaHealth/styles/fill = SubResource("Fill")
        """;
    }
}
