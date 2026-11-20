using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using Unity.XR.CoreUtils;

namespace PuenteLidar.EditorTools
{
    /// <summary>
    /// Configuración del proyecto y armado de la escena, por código.
    ///
    /// Está escrito como script y no hecho a mano en el inspector para que sea
    /// reproducible: el proyecto de Unity (Library, ProjectSettings generados)
    /// no se versiona entero, así que si alguien tiene que rearmarlo, esto lo
    /// deja igual en un paso en lugar de depender de recordar quince clics.
    /// </summary>
    public static class ConfigurarProyecto
    {
        const string RutaEscena = "Assets/Scenes/Puente.unity";

        [MenuItem("PuenteLidar/1. Configurar ajustes de iOS")]
        public static void ConfigurarIos()
        {
            PlayerSettings.companyName = "PuenteLidar";
            PlayerSettings.productName = "Puente LiDAR";

            // El identificador no conviene cambiarlo a la ligera: la firma con
            // Apple ID gratuito concede 10 identificadores por semana.
            PlayerSettings.SetApplicationIdentifier(
                NamedBuildTarget.iOS, "com.juanc.puentelidar");

            PlayerSettings.iOS.cameraUsageDescription =
                "La cámara es necesaria para la sesión de realidad aumentada que lee el LiDAR.";

            // ARKit exige 11 como mínimo; 14 es el piso real porque desde esa
            // versión existe el permiso de red local que necesita el UDP.
            PlayerSettings.iOS.targetOSVersionString = "14.0";
            PlayerSettings.iOS.targetDevice = iOSTargetDevice.iPhoneOnly;
            PlayerSettings.iOS.appleEnableAutomaticSigning = true;
            PlayerSettings.iOS.requiresFullScreen = true;

            // Metal únicamente: ARKit no funciona sobre OpenGL ES.
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, false);
            PlayerSettings.SetGraphicsAPIs(
                BuildTarget.iOS, new[] { UnityEngine.Rendering.GraphicsDeviceType.Metal });

            // La app se opera en vertical, con la pantalla siempre encendida.
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.Portrait;

            AssetDatabase.SaveAssets();
            Debug.Log("[PuenteLidar] Ajustes de iOS aplicados: " +
                      PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.iOS) +
                      " · iOS " + PlayerSettings.iOS.targetOSVersionString +
                      " · Metal");
        }

        [MenuItem("PuenteLidar/2. Crear escena AR")]
        public static void CrearEscena()
        {
            var escena = EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // --- AR Session ---
            var goSesion = new GameObject("AR Session");
            var sesion = goSesion.AddComponent<ARSession>();
            goSesion.AddComponent<ARInputManager>();

            // --- XR Origin con la AR Camera ---
            var goOrigin = new GameObject("XR Origin");
            var origin = goOrigin.AddComponent<XROrigin>();

            var goOffset = new GameObject("Camera Offset");
            goOffset.transform.SetParent(goOrigin.transform, false);

            var goCam = new GameObject("AR Camera");
            goCam.transform.SetParent(goOffset.transform, false);

            var cam = goCam.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 20f;
            goCam.tag = "MainCamera";

            goCam.AddComponent<ARCameraManager>();
            goCam.AddComponent<ARCameraBackground>();
            var oclusion = goCam.AddComponent<AROcclusionManager>();

            origin.Camera = cam;
            origin.CameraFloorOffsetObject = goOffset;

            // --- El puente y su HUD ---
            var goPuente = new GameObject("Puente LiDAR");
            var puente = goPuente.AddComponent<LidarBridge>();
            goPuente.AddComponent<ZoneHud>();

            // Los campos son [SerializeField] privados: se asignan por
            // SerializedObject, que es la forma correcta de hacerlo desde el
            // editor y además deja el cambio registrado para el undo.
            var so = new SerializedObject(puente);
            so.FindProperty("_occlusion").objectReferenceValue = oclusion;
            so.FindProperty("_session").objectReferenceValue = sesion;
            so.ApplyModifiedPropertiesWithoutUndo();

            Directory.CreateDirectory("Assets/Scenes");
            EditorSceneManager.SaveScene(escena, RutaEscena);

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(RutaEscena, true)
            };

            AssetDatabase.SaveAssets();
            Debug.Log("[PuenteLidar] Escena creada en " + RutaEscena +
                      " y agregada a Build Settings. AROcclusionManager y ARSession " +
                      "quedaron asignados en LidarBridge.");
        }

        /// <summary>Los dos pasos juntos, para llamarlo desde la línea de comandos.</summary>
        public static void ConfigurarTodo()
        {
            ConfigurarIos();
            CrearEscena();
        }
    }
}
