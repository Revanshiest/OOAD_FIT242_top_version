namespace SpaceBattle.Lib;

/// <summary>
/// Creates adapters that expose a role interface over a universal game object.
/// </summary>
/// <typeparam name="T">Role interface implemented by the created adapter.</typeparam>
public interface IAdapterFactory<T>
{
    T Create(IUObject obj);
}
