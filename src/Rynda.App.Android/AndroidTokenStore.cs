using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Rynda.Client;

namespace Rynda.App.Android;

/* name - что храним: токен входа или ключ уведомлений (PushKey) */
sealed class AndroidTokenStore(Context context, Uri api, string name = "api-token") : ITokenStore
{
    const string CipherName = "AES/GCM/NoPadding";
    const int IvLength = 12;
    string Entry { get; } = $"{name}-{ApiFiles.Suffix(api)}";

    /* Ключ, которым сервер закрывает текст уведомлений для этого телефона. Свой для каждого сервера, появляется при первой подписке */
    public static byte[] PushKey(Context context, Uri api)
    {
        lock (KeyLock)
        {
            var store = new AndroidTokenStore(context, api, "push-key");
            try
            {
                if (store.Get() is { } saved) return Convert.FromBase64String(saved);
            }
            catch (Exception e) when (e is TokenStoreException or FormatException) { }   // не прочитался - новый уйдёт на сервер при подписке
            var key = Rynda.Core.PushEnvelope.NewKey();
            store.Set(Convert.ToBase64String(key));
            return key;
        }
    }
    ISharedPreferences Preferences => context.GetSharedPreferences("rynda-account", FileCreationMode.Private)!;

    public string? Get()
    {
        var saved = Preferences.GetString(Entry, null);
        if (saved is null) return null;
        try
        {
            var packed = Convert.FromBase64String(saved);
            if (packed.Length <= IvLength) return null;
            using var cipher = Cipher.GetInstance(CipherName)!;
            using var parameters = new GCMParameterSpec(128, packed[..IvLength]);
            cipher.Init(CipherMode.DecryptMode, GetKey(), parameters);
            return Encoding.UTF8.GetString(cipher.DoFinal(packed[IvLength..])!);
        }
        catch (Exception e) when (e is GeneralSecurityException or FormatException or Java.IO.IOException)
        {
            throw new TokenStoreException(Tr("Токен устройства не удалось прочитать. Войдите заново."), e);
        }
    }

    public void Set(string token)
    {
        try
        {
            using var cipher = Cipher.GetInstance(CipherName)!;
            cipher.Init(CipherMode.EncryptMode, GetKey());
            var iv = cipher.GetIV()!;
            if (iv.Length != IvLength) throw new IOException(Tr("Android Keystore вернул неверную длину IV"));
            var encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(token))!;
            using var editor = Preferences.Edit()!;
            if (!editor.PutString(Entry, Convert.ToBase64String([.. iv, .. encrypted]))!.Commit())
                throw new IOException(Tr("Запись настроек не завершилась"));
        }
        catch (Exception e) when (e is GeneralSecurityException or IOException or Java.IO.IOException)
        {
            throw new TokenStoreException(Tr("Токен устройства не удалось сохранить"), e);
        }
    }

    public void Clear()
    {
        using var editor = Preferences.Edit()!;
        if (!editor.Remove(Entry)!.Commit())
            throw new TokenStoreException(Tr("Токен устройства не удалось удалить"), new IOException(Tr("Запись настроек не завершилась")));
    }

    static readonly object KeyLock = new();

    static IKey GetKey()
    {
        const string provider = "AndroidKeyStore";
        const string alias = "rynda-api-token";
        lock (KeyLock)
        {
            using var keyStore = KeyStore.GetInstance(provider)!;
            keyStore.Load(null);
            if (keyStore.GetKey(alias, null) is { } existing) return existing;
            using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, provider)!;
            using var parameters = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)!
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
                .Build();
            generator.Init(parameters);
            return generator.GenerateKey()!;
        }
    }
}
