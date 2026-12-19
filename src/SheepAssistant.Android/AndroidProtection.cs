using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using SheepAssistant.Desktop;

namespace SheepAssistant.Mobile;

// Only the Android Keystore provider can use this non-exportable key. Each encrypted
// record carries its own random IV; the account ID is authenticated, not a key.
internal sealed class AndroidProtection : ISecretProtection
{
    const string Provider = "AndroidKeyStore", Alias = "SheepAssistant.v2.1";
    const int IvSize = 12;
    static IKey Key(bool create)
    {
        using var keys = KeyStore.GetInstance(Provider)!;
        keys.Load(null);
        if (keys.GetKey(Alias, null) is { } existing) return existing;
        if (!create) throw new InvalidDataException("本机密钥不可用，请重新登录");
        using var builder = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetBlockModes(KeyProperties.BlockModeGcm!);
        builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone!);
        builder.SetKeySize(256); builder.SetRandomizedEncryptionRequired(true);
        using var spec = builder.Build();
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes!, Provider)!;
        generator.Init(spec);
        return generator.GenerateKey()!;
    }
    public byte[] Protect(Guid id, byte[] data)
    {
        using var key = Key(true);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(CipherMode.EncryptMode, key);
        cipher.UpdateAAD(id.ToByteArray());
        var iv = cipher.GetIV()!;
        if (iv.Length != IvSize) throw new InvalidDataException("无法生成安全的随机数");
        return [1, ..iv, ..cipher.DoFinal(data)!];
    }
    public byte[] Unprotect(Guid id, byte[] data)
    {
        if (data.Length < IvSize + 17 || data[0] != 1) throw new InvalidDataException("凭据格式错误");
        using var key = Key(false);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var spec = new GCMParameterSpec(128, data, 1, IvSize);
        cipher.Init(CipherMode.DecryptMode, key, spec);
        cipher.UpdateAAD(id.ToByteArray());
        return cipher.DoFinal(data, IvSize + 1, data.Length - IvSize - 1)!;
    }
}
