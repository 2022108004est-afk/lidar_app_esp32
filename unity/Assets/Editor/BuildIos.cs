using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor.Build;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEngine;
using UnityEngine.XR.Management;

namespace PuenteLidar.EditorTools
{
    /// <summary>
    /// Habilitación de ARKit y generación del proyecto de Xcode, por código.
    ///
    /// Las dos cosas se pueden hacer a mano desde la interfaz, pero acá tienen
    /// que ser automatizables: el build real lo hace una máquina macOS en la
    /// nube que no tiene a nadie para hacer clics.
    /// </summary>
    public static class BuildIos
    {
        const string RutaEscena = "Assets/Scenes/Puente.unity";
        const string CarpetaXr = "Assets/XR";
        const string ActivoXr = CarpetaXr + "/XRGeneralSettings.asset";
        const string LoaderArkit = "UnityEngine.XR.ARKit.ARKitLoader";

        [MenuItem("PuenteLidar/3. Habilitar ARKit en XR Plug-in Management")]
        public static void HabilitarArkit()
        {
            // El activo de XR no existe hasta que alguien abre la pantalla de
            // XR Plug-in Management, asi que hay que crearlo si falta.
            EditorBuildSettings.TryGetConfigObject(
                XRGeneralSettings.k_SettingsKey,
                out XRGeneralSettingsPerBuildTarget porPlataforma);

            if (porPlataforma == null)
            {
                Directory.CreateDirectory(CarpetaXr);
                porPlataforma = ScriptableObject
                    .CreateInstance<XRGeneralSettingsPerBuildTarget>();
                AssetDatabase.CreateAsset(porPlataforma, ActivoXr);
                AssetDatabase.SaveAssets();
                EditorBuildSettings.AddConfigObject(
                    XRGeneralSettings.k_SettingsKey, porPlataforma, true);
                Debug.Log("[PuenteLidar] Creado " + ActivoXr);
            }

            porPlataforma.CreateDefaultManagerSettingsForBuildTarget(BuildTargetGroup.iOS);
            var ajustes = porPlataforma.SettingsForBuildTarget(BuildTargetGroup.iOS);

            if (ajustes == null || ajustes.Manager == null)
                throw new Exception("No se pudo crear XRGeneralSettings para iOS.");

            bool ok = XRPackageMetadataStore.AssignLoader(
                ajustes.Manager, LoaderArkit, BuildTargetGroup.iOS);

            if (!ok)
                throw new Exception("No se pudo asignar " + LoaderArkit +
                                    ". Revisa que com.unity.xr.arkit este instalado.");

            ajustes.InitManagerOnStart = true;

            EditorUtility.SetDirty(porPlataforma);
            EditorUtility.SetDirty(ajustes);
            AssetDatabase.SaveAssets();

            // XR Management lee XRGeneralSettings.Instance al arrancar el player,
            // y esa instancia solo existe si el activo viaja en Preloaded Assets.
            // La pantalla de XR Plug-in Management lo agrega sola cuando se la
            // usa a mano; por codigo hay que hacerlo explicito.
            //
            // Sin esto la app compila, instala y corre, pero ARKit no se
            // inicializa nunca: ARSession se queda sin subsistemas, iOS no llega
            // a pedir permiso de camara, y no hay un solo frame de profundidad.
            // El fallo es silencioso, que es lo que lo hace caro de encontrar.
            var precarga = PlayerSettings.GetPreloadedAssets()
                                         .Where(a => a != null)
                                         .ToList();
            if (!precarga.Contains(porPlataforma))
            {
                precarga.Add(porPlataforma);
                PlayerSettings.SetPreloadedAssets(precarga.ToArray());
                Debug.Log("[PuenteLidar] XRGeneralSettings agregado a Preloaded Assets.");
            }

            // El paquete de ARKit agrega este define desde su propio
            // LoaderEnabledCheck, pero su constructor estatico hace
            // "if (Application.isBatchMode) return;" antes de llegar a hacerlo.
            // Compilando por linea de comandos, entonces, nunca se agrega: el
            // codigo C# del proveedor de ARKit queda compilado en vacio y
            // ARKitLoader.Initialize() devuelve false en el dispositivo.
            const string DefineArkit = "UNITY_XR_ARKIT_LOADER_ENABLED";
            var objetivo = NamedBuildTarget.iOS;
            var defines = new HashSet<string>(
                PlayerSettings.GetScriptingDefineSymbols(objetivo)
                              .Split(';')
                              .Where(d => !string.IsNullOrWhiteSpace(d)));
            if (defines.Add(DefineArkit))
            {
                PlayerSettings.SetScriptingDefineSymbols(objetivo, string.Join(";", defines));
                Debug.Log("[PuenteLidar] Define agregado: " + DefineArkit);
            }

            var activos = ajustes.Manager.activeLoaders;
            Debug.Log($"[PuenteLidar] ARKit habilitado para iOS. " +
                      $"Loaders activos: {activos.Count}");
            foreach (var l in activos)
                Debug.Log("[PuenteLidar]   loader: " + l.GetType().FullName);
        }

        [MenuItem("PuenteLidar/4. Generar proyecto de Xcode")]
        public static void GenerarXcode()
        {
            string destino = Path.GetFullPath("iosBuild");

            var opciones = new BuildPlayerOptions
            {
                scenes = new[] { RutaEscena },
                locationPathName = destino,
                target = BuildTarget.iOS,
                targetGroup = BuildTargetGroup.iOS,
                options = BuildOptions.None,
            };

            ForzarLoaderArkitHabilitado();

            Debug.Log("[PuenteLidar] Generando proyecto de Xcode en " + destino);

            BuildReport reporte = BuildPipeline.BuildPlayer(opciones);
            var r = reporte.summary;

            Debug.Log($"[PuenteLidar] Resultado: {r.result} · " +
                      $"{r.totalErrors} errores · {r.totalWarnings} avisos · " +
                      $"{r.totalTime.TotalSeconds:0.0}s · " +
                      $"{r.totalSize / (1024 * 1024)} MB");

            if (r.result != BuildResult.Succeeded)
                throw new Exception("El build fallo: " + r.result);
        }

        /// <summary>
        /// Marca el loader de ARKit como habilitado en su procesador de build.
        ///
        /// Ese flag decide si libUnityARKit.a entra al proyecto de Xcode, y en
        /// modo batch queda en false porque el constructor estatico del paquete
        /// se va antes de calcularlo. El resultado es un build que compila,
        /// instala y corre sin el proveedor nativo de ARKit: no hay subsistemas,
        /// ARSession se queda en None y no llega profundidad, sin un solo error.
        ///
        /// El tipo es internal, de ahi la reflexion. Si el paquete cambia y el
        /// campo desaparece, se avisa en lugar de seguir en silencio.
        /// </summary>
        static void ForzarLoaderArkitHabilitado()
        {
            var tipo = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEditor.XR.ARKit.ARKitBuildProcessor"))
                .FirstOrDefault(t => t != null);

            if (tipo == null)
            {
                Debug.LogWarning("[PuenteLidar] No se encontro ARKitBuildProcessor.");
                return;
            }

            var campo = tipo.GetField("loaderEnabled", BindingFlags.Public | BindingFlags.Static);
            if (campo == null)
            {
                Debug.LogWarning("[PuenteLidar] ARKitBuildProcessor.loaderEnabled ya no existe.");
                return;
            }

            campo.SetValue(null, true);
            Debug.Log("[PuenteLidar] loaderEnabled forzado a true para incluir libUnityARKit.a.");
        }

        /// <summary>Los dos pasos, para la linea de comandos.</summary>
        public static void Todo()
        {
            HabilitarArkit();
            GenerarXcode();
        }

        /// <summary>Reconfigura iOS y escena, corre pruebas, habilita ARKit y genera Xcode.</summary>
        public static void PrepararYGenerarXcode()
        {
            ConfigurarProyecto.ConfigurarTodo();
            DepthZonesSelfTest.Ejecutar();
            HabilitarArkit();
            GenerarXcode();
        }
    }
}
