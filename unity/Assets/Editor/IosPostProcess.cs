#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEngine;

namespace PuenteLidar.EditorTools
{
    /// <summary>
    /// Inyecta en el Info.plist las claves que iOS exige y que Unity no agrega
    /// por su cuenta.
    ///
    /// NSLocalNetworkUsageDescription es la importante: desde iOS 14, cualquier
    /// tráfico hacia la red local — y la difusión UDP lo es — queda bloqueado
    /// sin ella. El síntoma es desconcertante: la app arranca, el LiDAR
    /// funciona, los sockets no dan error, y los datagramas simplemente no
    /// llegan a ninguna parte.
    /// </summary>
    public static class IosPostProcess
    {
        [PostProcessBuild(999)]
        public static void OnPostProcessBuild(BuildTarget target, string pathToBuiltProject)
        {
            if (target != BuildTarget.iOS) return;

            string plistPath = Path.Combine(pathToBuiltProject, "Info.plist");
            if (!File.Exists(plistPath))
            {
                Debug.LogError($"[PuenteLidar] No se encontró Info.plist en {plistPath}");
                return;
            }

            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            var root = plist.root;

            root.SetString("NSLocalNetworkUsageDescription",
                "Esta app envía las mediciones del LiDAR al ESP32 por la red local.");

            // Unity la toma de Player Settings, pero si queda vacía el build
            // es rechazado al instalar. Mejor garantizarla.
            if (root["NSCameraUsageDescription"] == null)
            {
                root.SetString("NSCameraUsageDescription",
                    "La cámara es necesaria para la sesión de realidad aumentada que lee el LiDAR.");
            }

            // La app no sirve de nada sin LiDAR: declararlo evita que se instale
            // en un dispositivo incompatible y falle recién al abrirse.
            var caps = root["UIRequiredDeviceCapabilities"]?.AsArray() ??
                       root.CreateArray("UIRequiredDeviceCapabilities");
            bool yaEsta = false;
            foreach (var e in caps.values)
                if (e.AsString() == "arkit") yaEsta = true;
            if (!yaEsta) caps.AddString("arkit");

            plist.WriteToFile(plistPath);
            Debug.Log("[PuenteLidar] Info.plist actualizado: permiso de red local inyectado.");
        }
    }
}
#endif
