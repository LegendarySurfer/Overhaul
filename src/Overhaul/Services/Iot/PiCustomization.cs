using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Overhaul.Services.Iot;

/// <summary>Lo que se deja puesto en la Raspberry antes de su primer arranque. Lo vacío no se toca.</summary>
public sealed record PiSettings(string Hostname, string User, string Password, string WifiName, string WifiPassword,
    string WifiCountry, bool Ssh, string TimeZone, string Keyboard)
{
    /// <summary>Sin las contraseñas: así no salen nunca si alguien escribe estos datos en el registro.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Hostname = {Hostname}, User = {User}, WifiName = {WifiName}, WifiCountry = {WifiCountry}, Ssh = {Ssh}, TimeZone = {TimeZone}, Keyboard = {Keyboard}");
        return true;
    }
}

/// <summary>
/// Configura un sistema recién grabado antes de su primer arranque, como Raspberry Pi Imager: escribe en la partición de
/// arranque los archivos de cloud-init (Raspberry Pi OS desde Trixie y Ubuntu) o el guion firstrun.sh (Raspberry Pi OS
/// Bookworm y anteriores), y lo anuncia en cmdline.txt. La contraseña nunca va en claro: va cifrada (SHA-512 crypt).
/// </summary>
internal static class PiCustomization
{
    public static void Apply(string bootFolder, string initFormat, PiSettings settings, string releaseDate)
    {
        var cmdlineFile = Path.Combine(bootFolder, "cmdline.txt");
        if (!File.Exists(cmdlineFile)) throw new FileNotFoundException("La partición de arranque no tiene cmdline.txt: este sistema no se puede configurar así.");
        if (settings.WifiName.Any(char.IsControl) || settings.WifiPassword.Any(char.IsControl))
        {
            throw new ArgumentException("El nombre o la contraseña del Wi-Fi llevan caracteres que no valen.");
        }
        var cmdline = File.ReadAllText(cmdlineFile).Trim();
        var hash = settings.Password.Length > 0 ? ShaCrypt.Sha512(settings.Password) : "";

        // Sin país, Raspberry Pi OS deja el Wi-Fi bloqueado: Raspberry Pi Imager lo pone siempre también en cmdline.txt.
        if (settings.WifiName.Length > 0 && settings.WifiCountry.Length == 2)
        {
            cmdline += $" cfg80211.ieee80211_regdom={settings.WifiCountry.ToUpperInvariant()}";
        }

        if (initFormat == "systemd")
        {
            WriteLf(Path.Combine(bootFolder, "firstrun.sh"), FirstRunScript(settings, hash));
            cmdline += " systemd.run=/boot/firstrun.sh systemd.run_success_action=reboot systemd.unit=kernel-command-line.target";
        }
        else
        {
            var instance = $"overhaul-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            WriteLf(Path.Combine(bootFolder, "meta-data"), $"instance-id: {instance}\n");
            WriteLf(Path.Combine(bootFolder, "user-data"), UserData(settings, hash));
            if (settings.WifiName.Length > 0) WriteLf(Path.Combine(bootFolder, "network-config"), NetworkConfig(settings));
            cmdline += $" ds=nocloud;i={instance}";
        }
        WriteLf(cmdlineFile, cmdline);
        Log.Info($"Configuración del primer arranque escrita ({initFormat}, versión del {releaseDate}).");
    }

    /// <summary>cloud-init: el nombre del equipo, la zona horaria, el teclado, el usuario y el SSH.</summary>
    internal static string UserData(PiSettings s, string passwordHash)
    {
        var y = new StringBuilder("#cloud-config\nmanage_resolv_conf: false\n\n");
        if (s.Hostname.Length > 0)
        {
            y.Append($"hostname: {Quote(s.Hostname)}\nmanage_etc_hosts: true\npackages:\n- avahi-daemon\n\n");
            y.Append("apt:\n  preserve_sources_list: true\n  conf: |\n    Acquire {\n      Check-Date \"false\";\n    };\n\n");
        }
        if (s.TimeZone.Length > 0) y.Append($"timezone: {Quote(s.TimeZone)}\n");
        if (s.Keyboard.Length > 0) y.Append($"keyboard:\n  model: pc105\n  layout: {Quote(s.Keyboard)}\n");
        if (s.User.Length > 0 && passwordHash.Length > 0)
        {
            y.Append($"user:\n  name: {Quote(s.User)}\n  shell: /bin/bash\n  lock_passwd: false\n  passwd: {Quote(passwordHash)}\n  sudo: null\n\n");
        }
        if (s.Ssh)
        {
            y.Append("ssh_pwauth: true\n\nruncmd:\n  - [ systemctl, enable, --now, ssh ]\n");
        }
        return y.ToString();
    }

    /// <summary>cloud-init: el Wi-Fi (y el cable, por si acaso).</summary>
    internal static string NetworkConfig(PiSettings s)
    {
        var y = new StringBuilder("network:\n  version: 2\n  ethernets:\n    eth0:\n      dhcp4: true\n      dhcp6: true\n      optional: true\n");
        y.Append("  wifis:\n    wlan0:\n      dhcp4: true\n");
        if (s.WifiCountry.Length > 0) y.Append($"      regulatory-domain: {Quote(s.WifiCountry.ToUpperInvariant())}\n");
        y.Append($"      access-points:\n        {Quote(s.WifiName)}:\n");
        if (s.WifiPassword.Length > 0) y.Append($"          password: {Quote(s.WifiPassword)}\n");
        else y.Append("          auth:\n            key-management: none\n");
        y.Append("      optional: true\n");
        return y.ToString();
    }

    /// <summary>
    /// firstrun.sh, para los sistemas de antes de cloud-init: usa imager_custom (de raspberrypi-sys-mods), que viene en
    /// Raspberry Pi OS desde Bullseye. Se ejecuta una vez en el primer arranque, se borra a sí mismo y reinicia.
    /// </summary>
    internal static string FirstRunScript(PiSettings s, string passwordHash)
    {
        const string custom = "/usr/lib/raspberrypi-sys-mods/imager_custom";
        var sh = new StringBuilder("#!/bin/sh\n\nset +e\n\n");
        if (s.Hostname.Length > 0)
        {
            sh.Append($"if [ -f {custom} ]; then\n   {custom} set_hostname {Shell(s.Hostname)}\nelse\n");
            sh.Append($"   CURRENT_HOSTNAME=$(cat /etc/hostname | tr -d \" \\t\\n\\r\")\n   echo {Shell(s.Hostname)} >/etc/hostname\n");
            sh.Append($"   sed -i \"s/127.0.1.1.*$CURRENT_HOSTNAME/127.0.1.1\\t{SedSafe(s.Hostname)}/g\" /etc/hosts\nfi\n");
        }
        if (s.Ssh)
        {
            sh.Append($"if [ -f {custom} ]; then\n   {custom} enable_ssh\nelse\n   systemctl enable ssh\nfi\n");
        }
        if (s.User.Length > 0 && passwordHash.Length > 0)
        {
            sh.Append("FIRSTUSER=$(getent passwd 1000 | cut -d: -f1)\n");
            sh.Append("if [ -f /usr/lib/userconf-pi/userconf ]; then\n");
            sh.Append($"   /usr/lib/userconf-pi/userconf {Shell(s.User)} {Shell(passwordHash)}\nelse\n");
            sh.Append($"   echo \"$FIRSTUSER:\"{Shell(passwordHash)} | chpasswd -e\n");
            sh.Append($"   if [ \"$FIRSTUSER\" != {Shell(s.User)} ]; then\n");
            sh.Append($"      usermod -l {Shell(s.User)} \"$FIRSTUSER\"\n      usermod -m -d /home/{Shell(s.User)} {Shell(s.User)}\n");
            sh.Append($"      groupmod -n {Shell(s.User)} \"$FIRSTUSER\"\n   fi\nfi\n");
        }
        if (s.WifiName.Length > 0)
        {
            // La contraseña va ya convertida en su clave (PSK, 64 cifras hexadecimales), como hace Raspberry Pi Imager: sin
            // «-p», imager_custom la usa tal cual. El nombre, en hexadecimal en wpa_supplicant.conf: así ninguna comilla ni
            // carácter raro rompe el archivo.
            var psk = s.WifiPassword.Length > 0 ? WifiPsk(s.WifiName, s.WifiPassword) : "";
            var country = s.WifiCountry.ToUpperInvariant();
            sh.Append(psk.Length > 0
                ? $"if [ -f {custom} ]; then\n   {custom} set_wlan {Shell(s.WifiName)} {psk} {Shell(country)}\nelse\n"
                : $"if [ -f {custom} ]; then\n   {custom} set_wlan -p {Shell(s.WifiName)} '' {Shell(country)}\nelse\n");
            sh.Append("cat >/etc/wpa_supplicant/wpa_supplicant.conf <<'WPAEOF'\n");
            sh.Append($"country={country}\nctrl_interface=DIR=/var/run/wpa_supplicant GROUP=netdev\nap_scan=1\n\nupdate_config=1\nnetwork={{\n");
            sh.Append($"\tssid={Convert.ToHexStringLower(Encoding.UTF8.GetBytes(s.WifiName))}\n");
            sh.Append(psk.Length > 0 ? $"\tpsk={psk}\n" : "\tkey_mgmt=NONE\n");
            sh.Append("}\nWPAEOF\n   chmod 600 /etc/wpa_supplicant/wpa_supplicant.conf\n   rfkill unblock wifi\n");
            sh.Append("   for filename in /var/lib/systemd/rfkill/*:wlan ; do\n       echo 0 > $filename\n   done\nfi\n");
        }
        if (s.Keyboard.Length > 0 || s.TimeZone.Length > 0)
        {
            sh.Append($"if [ -f {custom} ]; then\n");
            if (s.Keyboard.Length > 0) sh.Append($"   {custom} set_keymap {Shell(s.Keyboard)}\n");
            if (s.TimeZone.Length > 0) sh.Append($"   {custom} set_timezone {Shell(s.TimeZone)}\n");
            sh.Append("fi\n");
        }
        sh.Append("rm -f /boot/firstrun.sh\nsed -i 's| systemd.run.*||g' /boot/cmdline.txt\nexit 0\n");
        return sh.ToString();
    }

    /// <summary>Una contraseña de Wi-Fi WPA: de 8 a 63 caracteres ASCII imprimibles, o la clave ya hecha (64 hexadecimales).</summary>
    public static bool IsValidWifiPassword(string password) =>
        password.Length is >= 8 and <= 63 && password.All(c => c is >= ' ' and <= '~') || IsHexPsk(password);

    private static bool IsHexPsk(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    /// <summary>La clave WPA (PSK) de una red: PBKDF2-HMAC-SHA1 de la contraseña con el nombre de la red, 4096 vueltas.</summary>
    internal static string WifiPsk(string ssid, string password) =>
        IsHexPsk(password)
            ? password.ToLowerInvariant()
            : Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(ssid), 4096, HashAlgorithmName.SHA1, 32));

    /// <summary>Entre comillas dobles de YAML, con las barras, comillas y caracteres de control escapados.</summary>
    internal static string Quote(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var c in value)
        {
            text.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\x{(int)c:x2}",
                _ => c.ToString(),
            });
        }
        return text.Append('"').ToString();
    }

    /// <summary>Entre comillas simples de la consola: nada de lo de dentro se interpreta.</summary>
    internal static string Shell(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string SedSafe(string value) => value.Replace("\\", "\\\\").Replace("/", "\\/").Replace("&", "\\&").Replace("\"", "\\\"");

    /// <summary>Con saltos de línea de Linux y sin BOM: los lee Linux, no Windows.</summary>
    private static void WriteLf(string path, string text) =>
        File.WriteAllText(path, text.Replace("\r\n", "\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
}

/// <summary>
/// SHA-512 crypt ($6$), el formato de contraseña de /etc/shadow que entienden todas las distribuciones de Linux. Sigue la
/// especificación de Ulrich Drepper («Unix crypt using SHA-256 and SHA-512»), con 5000 rondas.
/// </summary>
internal static class ShaCrypt
{
    private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static string Sha512(string password, string? salt = null)
    {
        salt ??= new string(Enumerable.Range(0, 16).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());
        var key = Encoding.UTF8.GetBytes(password.Replace("\r", "").Replace("\n", ""));
        var saltBytes = Encoding.UTF8.GetBytes(salt.Length > 16 ? salt[..16] : salt);
        const int rounds = 5000;

        var b = SHA512.HashData([.. key, .. saltBytes, .. key]);

        var a = new List<byte>(key);
        a.AddRange(saltBytes);
        for (var n = key.Length; n > 0; n -= 64) a.AddRange(b.Take(Math.Min(n, 64)));
        for (var n = key.Length; n > 0; n >>= 1) a.AddRange((n & 1) != 0 ? b : key);
        var digest = SHA512.HashData(a.ToArray());

        var dp = new List<byte>();
        for (var i = 0; i < key.Length; i++) dp.AddRange(key);
        var pBytes = Repeat(SHA512.HashData(dp.ToArray()), key.Length);

        var ds = new List<byte>();
        for (var i = 0; i < 16 + digest[0]; i++) ds.AddRange(saltBytes);
        var sBytes = Repeat(SHA512.HashData(ds.ToArray()), saltBytes.Length);

        for (var i = 0; i < rounds; i++)
        {
            var c = new List<byte>();
            c.AddRange((i & 1) != 0 ? pBytes : digest);
            if (i % 3 != 0) c.AddRange(sBytes);
            if (i % 7 != 0) c.AddRange(pBytes);
            c.AddRange((i & 1) != 0 ? digest : pBytes);
            digest = SHA512.HashData(c.ToArray());
        }

        var result = new StringBuilder("$6$").Append(Encoding.UTF8.GetString(saltBytes)).Append('$');
        int[][] order =
        [
            [0, 21, 42], [22, 43, 1], [44, 2, 23], [3, 24, 45], [25, 46, 4], [47, 5, 26], [6, 27, 48], [28, 49, 7], [50, 8, 29],
            [9, 30, 51], [31, 52, 10], [53, 11, 32], [12, 33, 54], [34, 55, 13], [56, 14, 35], [15, 36, 57], [37, 58, 16],
            [59, 17, 38], [18, 39, 60], [40, 61, 19], [62, 20, 41],
        ];
        foreach (var group in order) Encode(result, digest[group[0]], digest[group[1]], digest[group[2]], 4);
        Encode(result, 0, 0, digest[63], 2);
        return result.ToString();
    }

    private static byte[] Repeat(byte[] hash, int length)
    {
        var result = new byte[length];
        for (var i = 0; i < length; i++) result[i] = hash[i % hash.Length];
        return result;
    }

    private static void Encode(StringBuilder text, byte b2, byte b1, byte b0, int count)
    {
        var w = (b2 << 16) | (b1 << 8) | b0;
        for (var i = 0; i < count; i++)
        {
            text.Append(Alphabet[w & 0x3f]);
            w >>= 6;
        }
    }
}
