using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class UnityClientAssetTemplates
{
    public const string GameClientGuid = "11a1f98ba46486884b824d248c98d6e3";
    public const string GameControllerGuid = "25a1b8c3d2e4f6a7b8c9d0e1f2a3b4cd";
    public const string GameUxmlGuid = "3a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d";
    public const string GameUssGuid = "4b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6e";
    public const string InputActionsGuid = "6c3d4e5f6a7b8c9d0e1f2a3b4c5d6e7f";
    public const string GameSceneGuid = "57a244091a9bb4d7a9f119d19bc86c01";
    public const string PanelSettingsGuid = "0c8089bab5856fe4d8f88e6f526fd306";
    public const string RuntimeThemeGuid = "9a59d5efd84abc44da5e32a04db78d26";
    public const string ImportGuardGuid = "0fdc9d512cbf4d71a198872e996940f7";
    public const string DefaultSceneLoaderGuid = "6d3dc0f7c4f3410e9e6ed70b8e18e8a8";

    // Label these before the first import so NuGetForUnity does not rewrite the metadata mid-import.
    public static string RenderNuGetConfigMeta(string guid) => $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        labels:
        - NuGetForUnity
        PluginImporter:
          externalObjects: {}
          serializedVersion: 2
          platformData:
          - first:
              Any:
            second:
              enabled: 1
              settings: {}
        """;

    public static string RenderMonoScriptMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        MonoImporter:
          externalObjects: {}
          serializedVersion: 2
          defaultReferences: []
          executionOrder: 0
          icon: {instanceID: 0}
          userData:
          assetBundleName:
          assetBundleVariant:
        """;
    }

    public static string RenderUxmlMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        ScriptedImporter:
          internalIDToNameTable: []
          externalObjects: {}
          serializedVersion: 2
          userData:
          assetBundleName:
          assetBundleVariant:
          script: {fileID: 13804, guid: 0000000000000000e000000000000000, type: 0}
        """;
    }

    public static string RenderUssMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        ScriptedImporter:
          internalIDToNameTable: []
          externalObjects: {}
          serializedVersion: 2
          userData:
          assetBundleName:
          assetBundleVariant:
          script: {fileID: 12385, guid: 0000000000000000e000000000000000, type: 0}
          disableValidation: 0
        """;
    }

    public static string RenderTssMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        ScriptedImporter:
          internalIDToNameTable: []
          externalObjects: {}
          serializedVersion: 2
          userData:
          assetBundleName:
          assetBundleVariant:
          script: {fileID: 12388, guid: 0000000000000000e000000000000000, type: 0}
          disableValidation: 0
        """;
    }

    public static string RenderInputActions()
    {
        return """
        {
          "name": "LakonaInputActions",
          "maps": [
            {
              "name": "Player",
              "id": "c66f74f2-f270-4d2c-8174-f856c173308b",
              "actions": [
                {
                  "name": "Move",
                  "type": "Value",
                  "id": "8f451bed-340a-4841-941d-2de211d8ff35",
                  "expectedControlType": "Vector2",
                  "processors": "",
                  "interactions": "",
                  "initialStateCheck": true
                }
              ],
              "bindings": [
                {
                  "name": "",
                  "id": "5713188c-80b0-40df-822d-bc1b54b81b82",
                  "path": "<Gamepad>/leftStick",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": false
                },
                {
                  "name": "WASD",
                  "id": "235307da-ae68-4898-acb2-4fc6de69a9ce",
                  "path": "Dpad",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": true,
                  "isPartOfComposite": false
                },
                {
                  "name": "up",
                  "id": "a5612595-a421-4c9d-b089-e6e6cdce49f7",
                  "path": "<Keyboard>/w",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "down",
                  "id": "2df48f76-c1bf-438f-8c66-c5fd0e2dc1f1",
                  "path": "<Keyboard>/s",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "left",
                  "id": "eac8a9a0-6e79-4e35-8a21-71833dd908b3",
                  "path": "<Keyboard>/a",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "right",
                  "id": "538bc295-e566-4304-b11a-915bdac5e639",
                  "path": "<Keyboard>/d",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "Arrows",
                  "id": "9084b649-3817-4235-9489-41c5759d2aac",
                  "path": "Dpad",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": true,
                  "isPartOfComposite": false
                },
                {
                  "name": "up",
                  "id": "6f1f990e-100a-4100-af98-085784ae0a52",
                  "path": "<Keyboard>/upArrow",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "down",
                  "id": "3b42d60f-2417-430d-915a-6fb0dad026df",
                  "path": "<Keyboard>/downArrow",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "left",
                  "id": "a0a33689-f3f5-4c7a-8124-b1f4891623f3",
                  "path": "<Keyboard>/leftArrow",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                },
                {
                  "name": "right",
                  "id": "9b3dd172-1d60-4096-b91c-47e3b38e9510",
                  "path": "<Keyboard>/rightArrow",
                  "interactions": "",
                  "processors": "",
                  "groups": "",
                  "action": "Move",
                  "isComposite": false,
                  "isPartOfComposite": true
                }
              ]
            }
          ],
          "controlSchemes": []
        }
        """;
    }

    public static string RenderInputActionsMeta()
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{InputActionsGuid}}
        ScriptedImporter:
          internalIDToNameTable: []
          externalObjects: {}
          serializedVersion: 2
          userData:
          assetBundleName:
          assetBundleVariant:
          script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}
          generateWrapperCode: 0
          wrapperCodePath:
          wrapperClassName:
          wrapperCodeNamespace:
        """;
    }

    public static string RenderNativeAssetMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        NativeFormatImporter:
          externalObjects: {}
          mainObjectFileID: 11400000
          userData:
          assetBundleName:
          assetBundleVariant:
        """;
    }

    public static string RenderSceneMeta(string guid)
    {
        return $$"""
        fileFormatVersion: 2
        guid: {{guid}}
        DefaultImporter:
          externalObjects: {}
          userData:
          assetBundleName:
          assetBundleVariant:
        """;
    }

    public static string RenderGameUxml()
    {
        return """
        <ui:UXML xmlns:ui="UnityEngine.UIElements">
          <Style src="Game.uss" />
          <ui:VisualElement class="root">
            <ui:VisualElement name="hud" class="hud" picking-mode="Ignore">
              <ui:VisualElement name="player-color" class="player-color" />
              <ui:Label name="player-label" class="player-name" />
              <ui:VisualElement class="health-track"><ui:VisualElement name="health-fill" class="health-fill" /></ui:VisualElement>
              <ui:Label name="health-label" class="metric-label" />
              <ui:Label name="score-label" class="score-label" />
            </ui:VisualElement>
            <ui:VisualElement name="arena-view" class="arena-view" picking-mode="Ignore" />
            <ui:VisualElement name="login-panel" class="login-panel">
              <ui:Label text="LAKONA" class="brand" />
              <ui:Label text="ARENA" class="title-primary" />
              <ui:Label text="WASD   /   MOVE        +        AUTO FIRE" class="controls" />
              <ui:Label text="CALLSIGN" class="callsign" />
              <ui:VisualElement class="login-action">
                <ui:TextField name="name-field" max-length="20" class="name-field" />
                <ui:Button name="connect-button" text="PLAY" class="connect-button" />
              </ui:VisualElement>
              <ui:Label name="status-label" class="status-label" />
            </ui:VisualElement>
          </ui:VisualElement>
        </ui:UXML>
        """;
    }

    public static string RenderGameUss()
    {
        return """
        .root {
            flex-grow: 1;
            color: rgb(240, 245, 255);
            background-color: rgb(10, 18, 29);
            overflow: hidden;
        }
        .root Label { margin: 0; padding: 0; color: rgb(240, 245, 255); -unity-text-align: middle-left; }
        .arena-view { flex-grow: 1; overflow: hidden; }
        .login-panel {
            position: absolute;
            left: 8%;
            top: 0;
            bottom: 0;
            width: 84%;
            max-width: 316px;
            justify-content: center;
        }
        .root .brand {
            color: rgb(89, 246, 197);
            font-size: 16px;
            letter-spacing: 5px;
            -unity-font-style: bold;
            padding-left: 10px;
            border-left-width: 4px;
            border-left-color: rgb(89, 246, 197);
        }
        .root .title-primary { font-size: 78px; height: 88px; -unity-font-style: bold-and-italic; }
        .root .controls { color: rgb(155, 180, 202); font-size: 12px; letter-spacing: 1px; }
        .root .callsign { margin-top: 32px; margin-bottom: 8px; font-size: 12px; letter-spacing: 2px; -unity-font-style: bold; }
        .login-action { flex-direction: row; height: 44px; flex-shrink: 0; }
        .name-field { flex-grow: 1; flex-basis: 0; min-width: 0; padding: 0; margin: 0; }
        .name-field .unity-text-field__input {
            padding-left: 12px;
            margin: 0;
            font-size: 17px;
            color: rgb(240, 245, 255);
            background-color: rgb(22, 36, 53);
            border-radius: 5px;
            border-width: 1px;
            border-color: rgb(63, 86, 110);
            --unity-cursor-color: rgb(89, 246, 197);
        }
        .name-field .unity-text-field__input:focus { border-color: rgb(89, 246, 197); }
        .connect-button {
            width: 112px;
            margin: 0 0 0 8px;
            padding: 0;
            flex-shrink: 0;
            font-size: 14px;
            -unity-font-style: bold;
            color: rgb(7, 29, 31);
            border-radius: 5px;
            border-width: 0;
            background-color: rgb(89, 246, 197);
        }
        .connect-button:hover { background-color: rgb(151, 255, 225); }
        .connect-button:active { background-color: rgb(52, 207, 168); }
        .connect-button:disabled { font-size: 11px; }
        .root .status-label {
            margin-top: 8px;
            height: 36px;
            font-size: 13px;
            color: rgb(255, 154, 140);
            white-space: normal;
            overflow: hidden;
            -unity-text-align: upper-left;
        }
        .hud {
            display: none;
            height: 38px;
            flex-shrink: 0;
            flex-direction: row;
            align-items: center;
            padding: 0 14px;
            background-color: rgb(16, 27, 42);
            border-bottom-width: 1px;
            border-bottom-color: rgb(38, 59, 80);
        }
        .player-color { width: 9px; height: 9px; border-radius: 5px; margin-right: 8px; flex-shrink: 0; }
        .root .player-name {
            max-width: 28%;
            overflow: hidden;
            white-space: nowrap;
            text-overflow: ellipsis;
            font-size: 14px;
            -unity-font-style: bold;
            margin-right: 14px;
        }
        .health-track { width: 16%; max-width: 144px; min-width: 20px; height: 6px; background-color: rgb(43, 62, 82); border-radius: 3px; overflow: hidden; }
        .health-fill { height: 100%; background-color: rgb(89, 246, 197); }
        .root .metric-label { margin-left: 8px; font-size: 12px; flex-shrink: 0; }
        .root .score-label { flex-grow: 1; flex-shrink: 0; font-size: 14px; -unity-font-style: bold; color: rgb(89, 246, 197); -unity-text-align: middle-right; }
        .compact .title-primary { font-size: 56px; height: 66px; }
        .compact .callsign { margin-top: 16px; }
        .compact .controls { font-size: 10px; }
        .compact .player-name { display: none; }
        """;
    }

    public static string RenderGameScene(TransportKind transport, int port = 20000)
    {
        var path = transport == TransportKind.WebSocket ? "_serverPath: /ws" : string.Empty;
        return RenderSceneHeader() + $$"""
        --- !u!1 &217437972
        GameObject:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          serializedVersion: 6
          m_Component:
          - component: {fileID: 217437974}
          - component: {fileID: 217437975}
          - component: {fileID: 217437973}
          m_Layer: 0
          m_Name: Lakona Arena Game
          m_TagString: Untagged
          m_Icon: {fileID: 0}
          m_NavMeshLayer: 0
          m_StaticEditorFlags: 0
          m_IsActive: 1
        --- !u!114 &217437973
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: 217437972}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 11500000, guid: {{GameControllerGuid}}, type: 3}
          m_Name:
          m_EditorClassIdentifier:
          _serverHost: 127.0.0.1
          _serverPort: {{port}}
          {{path}}
          _inputActions: {fileID: -944628639613478452, guid: {{InputActionsGuid}}, type: 3}
        --- !u!114 &217437975
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: 217437972}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 19102, guid: 0000000000000000e000000000000000, type: 0}
          m_Name:
          m_EditorClassIdentifier:
          m_PanelSettings: {fileID: 11400000, guid: {{PanelSettingsGuid}}, type: 2}
          m_ParentUI: {fileID: 0}
          sourceAsset: {fileID: 9197481963319205126, guid: {{GameUxmlGuid}}, type: 3}
          m_SortingOrder: 0
        --- !u!4 &217437974
        Transform:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: 217437972}
          serializedVersion: 2
          m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
          m_LocalPosition: {x: 0, y: 0, z: 0}
          m_LocalScale: {x: 1, y: 1, z: 1}
          m_ConstrainProportionsScale: 0
          m_Children: []
          m_Father: {fileID: 0}
          m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}
        {{RenderMainCamera(217438972, 217438973, 217438974, 217438975)}}
        {{RenderInputSystemEventSystem(217439972, 217439973, 217439974, 217439975)}}
        --- !u!1660057539 &9223372036854775807
        SceneRoots:
          m_ObjectHideFlags: 0
          m_Roots:
          - {fileID: 217437974}
          - {fileID: 217438973}
          - {fileID: 217439975}
        """;
    }

    public static string RenderGameEditorBuildSettings()
    {
        return $$"""
        %YAML 1.1
        %TAG !u! tag:unity3d.com,2011:
        --- !u!1045 &1
        EditorBuildSettings:
          m_ObjectHideFlags: 0
          serializedVersion: 2
          m_Scenes:
          - enabled: 1
            path: Assets/Scenes/Game.unity
            guid: {{GameSceneGuid}}
          m_configObjects: {}
        """;
    }

    public static string RenderPlayerSettings(string productName)
    {
        var yamlProductName = productName.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
        %YAML 1.1
        %TAG !u! tag:unity3d.com,2011:
        --- !u!129 &1
        PlayerSettings:
          m_ObjectHideFlags: 0
          serializedVersion: 26
          companyName: Lakona
          productName: '{{yamlProductName}}'
          defaultScreenWidth: 800
          defaultScreenHeight: 600
          defaultIsNativeResolution: 0
          runInBackground: 1
          forceSingleInstance: 0
          useFlipModelSwapchain: 1
          resizableWindow: 1
          visibleInBackground: 1
          allowFullscreenSwitch: 1
          fullscreenMode: 3
          activeInputHandler: 1
        """;
    }

    public static string RenderDefaultRuntimeTheme()
    {
        return """
        @import url("unity-theme://default");
        """;
    }

    public static string RenderPanelSettingsAsset()
    {
        return $$"""
        %YAML 1.1
        %TAG !u! tag:unity3d.com,2011:
        --- !u!114 &11400000
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: 0}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 19101, guid: 0000000000000000e000000000000000, type: 0}
          m_Name: LakonaGamePanelSettings
          m_EditorClassIdentifier:
          themeUss: {fileID: -4733365628477956816, guid: {{RuntimeThemeGuid}}, type: 3}
          m_TargetTexture: {fileID: 0}
          m_ScaleMode: 0
          m_ReferenceSpritePixelsPerUnit: 100
          m_Scale: 1
          m_ReferenceDpi: 96
          m_FallbackDpi: 96
          m_ReferenceResolution: {x: 1200, y: 800}
          m_ScreenMatchMode: 0
          m_Match: 0
          m_SortingOrder: 0
          m_TargetDisplay: 0
          m_ClearDepthStencil: 1
          m_ClearColor: 0
          m_ColorClearValue: {r: 0, g: 0, b: 0, a: 0}
          textSettings: {fileID: 0}
        """;
    }

    internal static string RenderSceneHeader()
    {
        return """
        %YAML 1.1
        %TAG !u! tag:unity3d.com,2011:
        --- !u!29 &1
        OcclusionCullingSettings:
          m_ObjectHideFlags: 0
          serializedVersion: 2
          m_OcclusionBakeSettings:
            smallestOccluder: 5
            smallestHole: 0.25
            backfaceThreshold: 100
          m_SceneGUID: 00000000000000000000000000000000
          m_OcclusionCullingData: {fileID: 0}
        --- !u!104 &2
        RenderSettings:
          m_ObjectHideFlags: 0
          serializedVersion: 9
          m_Fog: 0
          m_FogColor: {r: 0.5, g: 0.5, b: 0.5, a: 1}
          m_FogMode: 3
          m_FogDensity: 0.01
          m_LinearFogStart: 0
          m_LinearFogEnd: 300
          m_AmbientSkyColor: {r: 0.212, g: 0.227, b: 0.259, a: 1}
          m_AmbientEquatorColor: {r: 0.114, g: 0.125, b: 0.133, a: 1}
          m_AmbientGroundColor: {r: 0.047, g: 0.043, b: 0.035, a: 1}
          m_AmbientIntensity: 1
          m_AmbientMode: 0
          m_SubtractiveShadowColor: {r: 0.42, g: 0.478, b: 0.627, a: 1}
          m_SkyboxMaterial: {fileID: 10304, guid: 0000000000000000f000000000000000, type: 0}
          m_HaloStrength: 0.5
          m_FlareStrength: 1
          m_FlareFadeSpeed: 3
          m_HaloTexture: {fileID: 0}
          m_SpotCookie: {fileID: 10001, guid: 0000000000000000e000000000000000, type: 0}
          m_DefaultReflectionMode: 0
          m_DefaultReflectionResolution: 128
          m_ReflectionBounces: 1
          m_ReflectionIntensity: 1
          m_CustomReflection: {fileID: 0}
          m_Sun: {fileID: 0}
          m_UseRadianceAmbientProbe: 0
        --- !u!157 &3
        LightmapSettings:
          m_ObjectHideFlags: 0
          serializedVersion: 12
          m_GIWorkflowMode: 1
          m_GISettings:
            serializedVersion: 2
            m_BounceScale: 1
            m_IndirectOutputScale: 1
            m_AlbedoBoost: 1
            m_EnvironmentLightingMode: 0
            m_EnableBakedLightmaps: 1
            m_EnableRealtimeLightmaps: 0
          m_LightingDataAsset: {fileID: 0}
          m_LightingSettings: {fileID: 0}
        --- !u!196 &4
        NavMeshSettings:
          serializedVersion: 2
          m_ObjectHideFlags: 0
          m_NavMeshData: {fileID: 0}

        """;
    }

    private static string RenderInputSystemEventSystem(int gameObjectId, int inputModuleId, int eventSystemId, int transformId)
    {
        return $$"""
        --- !u!1 &{{gameObjectId}}
        GameObject:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          serializedVersion: 6
          m_Component:
          - component: {fileID: {{transformId}}}
          - component: {fileID: {{inputModuleId}}}
          - component: {fileID: {{eventSystemId}}}
          m_Layer: 0
          m_Name: EventSystem
          m_TagString: Untagged
          m_Icon: {fileID: 0}
          m_NavMeshLayer: 0
          m_StaticEditorFlags: 0
          m_IsActive: 1
        --- !u!114 &{{inputModuleId}}
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 11500000, guid: 01614664b831546d2ae94a42149d80ac, type: 3}
          m_Name:
          m_EditorClassIdentifier:
          m_MoveRepeatDelay: 0.5
          m_MoveRepeatRate: 0.1
          m_ActionsAsset: {fileID: 0}
          m_PointAction: {fileID: 0}
          m_MoveAction: {fileID: 0}
          m_SubmitAction: {fileID: 0}
          m_CancelAction: {fileID: 0}
          m_LeftClickAction: {fileID: 0}
          m_MiddleClickAction: {fileID: 0}
          m_RightClickAction: {fileID: 0}
          m_ScrollWheelAction: {fileID: 0}
          m_TrackedDevicePositionAction: {fileID: 0}
          m_TrackedDeviceOrientationAction: {fileID: 0}
          m_DeselectOnBackgroundClick: 1
          m_PointerBehavior: 0
          m_CursorLockBehavior: 0
        --- !u!114 &{{eventSystemId}}
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 11500000, guid: 76c392e42b5098c458856cdf6ecaaaa1, type: 3}
          m_Name:
          m_EditorClassIdentifier:
          m_FirstSelected: {fileID: 0}
          m_sendNavigationEvents: 1
          m_DragThreshold: 10
        --- !u!4 &{{transformId}}
        Transform:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          serializedVersion: 2
          m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
          m_LocalPosition: {x: 0, y: 0, z: 0}
          m_LocalScale: {x: 1, y: 1, z: 1}
          m_ConstrainProportionsScale: 0
          m_Children: []
          m_Father: {fileID: 0}
          m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}
        """;
    }

    private static string RenderMainCamera(int gameObjectId, int transformId, int cameraId, int audioListenerId)
    {
        return $$"""
        --- !u!1 &{{gameObjectId}}
        GameObject:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          serializedVersion: 6
          m_Component:
          - component: {fileID: {{transformId}}}
          - component: {fileID: {{cameraId}}}
          - component: {fileID: {{audioListenerId}}}
          m_Layer: 0
          m_Name: Main Camera
          m_TagString: MainCamera
          m_Icon: {fileID: 0}
          m_NavMeshLayer: 0
          m_StaticEditorFlags: 0
          m_IsActive: 1
        --- !u!4 &{{transformId}}
        Transform:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          serializedVersion: 2
          m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
          m_LocalPosition: {x: 0, y: 1, z: -10}
          m_LocalScale: {x: 1, y: 1, z: 1}
          m_ConstrainProportionsScale: 0
          m_Children: []
          m_Father: {fileID: 0}
          m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}
        --- !u!20 &{{cameraId}}
        Camera:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          m_Enabled: 1
          serializedVersion: 2
          m_ClearFlags: 1
          m_BackGroundColor: {r: 0.039215688, g: 0.05882353, b: 0.039215688, a: 0}
          m_projectionMatrixMode: 1
          m_GateFitMode: 2
          m_FOVAxisMode: 0
          m_Iso: 200
          m_ShutterSpeed: 0.005
          m_Aperture: 16
          m_FocusDistance: 10
          m_FocalLength: 50
          m_BladeCount: 5
          m_Curvature: {x: 2, y: 11}
          m_BarrelClipping: 0.25
          m_Anamorphism: 0
          m_SensorSize: {x: 36, y: 24}
          m_LensShift: {x: 0, y: 0}
          m_NormalizedViewPortRect:
            serializedVersion: 2
            x: 0
            y: 0
            width: 1
            height: 1
          near clip plane: 0.3
          far clip plane: 1000
          field of view: 60
          orthographic: 0
          orthographic size: 5
          m_Depth: -1
          m_CullingMask:
            serializedVersion: 2
            m_Bits: 4294967295
          m_RenderingPath: -1
          m_TargetTexture: {fileID: 0}
          m_TargetDisplay: 0
          m_TargetEye: 3
          m_HDR: 1
          m_AllowMSAA: 1
          m_AllowDynamicResolution: 0
          m_ForceIntoRT: 0
          m_OcclusionCulling: 1
          m_StereoConvergence: 10
          m_StereoSeparation: 0.022
        --- !u!81 &{{audioListenerId}}
        AudioListener:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: {{gameObjectId}}}
          m_Enabled: 1
        """;
    }
}
