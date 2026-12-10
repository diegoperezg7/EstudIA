using System.Text.Json;
using EstudIA.Core;
using Windows.Security.Credentials;

namespace EstudIA.App;

/// <summary>
/// La sesión de la nube en el almacén de credenciales de Windows (Administrador de credenciales), cifrada para el
/// usuario. Nunca en un fichero de la app.
/// </summary>
public static class SessionStore
{
    private const string Resource = "EstudIA.nube";

    public static CloudSession? Load()
    {
        try
        {
            var c = new PasswordVault().FindAllByResource(Resource).FirstOrDefault();
            if (c is null) return null;
            c.RetrievePassword();
            return JsonSerializer.Deserialize<CloudSession>(c.Password);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null; // no hay ninguna guardada (FindAllByResource lanza si no existe)
        }
    }

    public static void Save(CloudSession s)
    {
        Clear();
        new PasswordVault().Add(new PasswordCredential(Resource, s.Email, JsonSerializer.Serialize(s)));
    }

    public static void Clear()
    {
        var vault = new PasswordVault();
        try
        {
            foreach (var c in vault.FindAllByResource(Resource)) vault.Remove(c);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
