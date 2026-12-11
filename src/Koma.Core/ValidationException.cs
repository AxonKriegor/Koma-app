namespace Koma.Core;

/// <summary>
/// Datos no válidos introducidos por el usuario. El mensaje se puede mostrar tal cual. Es la base de las excepciones de
/// validación de los módulos (Koma.Series puede derivar de esta).
/// </summary>
public class ValidationException(string message) : Exception(message);
