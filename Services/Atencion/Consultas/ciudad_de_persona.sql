/* La ciudad donde vive la persona (Cl03Personas.DomicilioCiudad, un código de Tg04Ciudades): el buscador de la red arranca ahí.
   Solo lectura. */
SELECT TOP 1 cd.CodigoCiudad, NombreCiudad = LTRIM(RTRIM(cd.NombreCiudad))
FROM Salud.dbo.Cl03Personas p WITH (NOLOCK)
JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = p.DomicilioCiudad
WHERE p.PersonaNumero = TRY_CAST(@persona AS int) AND cd.CodigoCiudad > 0 AND LEN(LTRIM(RTRIM(ISNULL(cd.NombreCiudad, '')))) > 0;
