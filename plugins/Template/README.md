# pacanido plugin template

```sh
dotnet new install plugins/Template
dotnet new pacanido-plugin -n Acme.Lookup --pluginId org.acme.lookup
```

The project references the `Pacanido.Plugins.Abstractions` package from the release assets. Add the folder that holds the downloaded `.nupkg` as a package source, for example `dotnet nuget add source ~/pacanido-packages`. See [PLUGINS.md](../../PLUGINS.md) for packaging and publishing.
