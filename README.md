![OceanViz Logo](docs/imgs/OceanViz_logo_small.png)
---
- An open-source API for 3D visualization of underwater environments
- A library of 3D assets of marine life and environments
- A framework that can be extended to visualize more marine ecosystems
- Built on top of the Unity game engine

# Video Overview:
https://github.com/user-attachments/assets/562791c3-94cd-465c-be56-20042c5e85c6



# Features:
Split-screen: Visualize up to 4 scenarios - or up to four time slices of a single scenario - simultaneously by varying species densities and water quality, providing immediate  visual impact how ecosystem states differ:
![Screenshot 2024-12-15 110259](https://github.com/user-attachments/assets/f90c5584-6a74-4b1c-b0ef-72e457518c2e)

Realism: The environment is generated from a library of assets based on rules to create a rich and believable world:
![Screenshot 2024-12-15 105744](https://github.com/user-attachments/assets/767404d8-a0e4-4878-8b8d-0bc3c213fca4)

Performance: Uses numerous SoA (structure of arrays) techniques, Burst jobs and ECS to ensure high performance even with massive numbers of fish on-screen:
![Screenshot 2024-12-15 111922](https://github.com/user-attachments/assets/0b014453-1c63-435e-850d-d0df4c1347c8)

Programmable: Uses simple JSON data structure to drive the visualization:
![Screenshot 2024-12-15 112945](https://github.com/user-attachments/assets/7dd5f5d1-1662-40fa-818b-5af997eb9ae7)

Asset Library: Over 50 ready-to-use entities including fish, mammals, birds, invertebrates, and manmade objects:
![Screenshot 2024-12-15 113920](https://github.com/user-attachments/assets/b08c19f7-2c7c-4a11-b67d-834147fb6cfe)

Reusable and scalable: Built with Unity Game Engine and easy to make changes
![image](https://github.com/user-attachments/assets/f67086b1-0714-4f7b-8ef3-9e22074cdfec)


# Development:
### Software Requirement
- Unity 6.3 LTS (`6000.3.10f1`), installed through [Unity Hub](https://unity.com/download)
  - Other 6.3 patch versions usually work but are not tested
  - Unity Hub can also install Visual Studio, which is needed for software development
- [Blender 4.3](https://www.blender.org/download/)
  - Only needed if you want to make changes or additions to the 3D assets library
- Development is done on Windows 10/11, but the source code is cross-platform since Unity itself runs on Windows, MacOS, and Linux.

### Hardware Requirement
- X64 architecture Quad Core Intel i5 or Ryzen 5 processor
- 8GB of RAM, 16GB preferred for development
- DirectX12 capable GPU with 4GB of video RAM (Geforce 20xx+ or Radeon RX 5000 series or higher)
- Integrated graphics are also supported if it's relatively modern (Intel Iris Xe or AMD Radeon 680M)

### Quick Start
1. Install the Unity Hub launcher, then install Unity 6.3 LTS (`6000.3.10f1`) as outlined in the Software Requirement section.
2. Clone or download this repository.
3. In Unity Hub, choose **Add > Add project from disk** and select the `OceanViz3` folder from this repository, then double click the project to launch the editor.
4. Initial loading of the project will take 3-5 minutes since Unity has to build a lot of cache files.
5. Once the Unity editor is open, open the scene `OceanViz3/Assets/Scenes/Main/Main.unity`. This is the basis for our underwater environment.
6. Press the triangle 'Play' button at the top of the screen to start the visualization. (Play mode always starts `Main.unity` via `DefaultSceneLoader`, whichever scene is open.)
7. Once the visualization is loaded, use the on-screen UI in the sidebar on the left to add/remove species, and change the environment.


### API Access
Because Oceanviz is designed to be an open-ended framework, the source provided acts as a starting point for you to build your own ecosystem.

There are 3 primary ways to control Oceanviz:
1. Via the on-screen UI (Simulation Mode and the Asset Browser)
2. Via C# scripts using the `SimulationAPI`
3. Via scene files (`.ov3scene`), which contain JSON, so other software (for example an ecosystem model) can write a complete setup.

### Documentation
The complete, up-to-date documentation is a set of HTML pages in the [docs](docs/index.html) folder. Open [docs/index.html](docs/index.html) in a browser to browse or search the full manual.

- **Getting started** — [Installation and first run](docs/getting-started.html), [Key concepts](docs/concepts.html)
- **User manual** — [Interface and controls](docs/interface.html), [Species groups and views](docs/species-groups.html), [Locations and environment](docs/environment.html), [Scene files](docs/scene-files.html), [Procedural locations](docs/procedural-locations.html)
- **Content creation** — [Adding a location](docs/adding-locations.html), [Species presets](docs/species-presets.html), [Seabed placement rules](docs/placement-rules.html), [Creating 3D assets](docs/creating-assets.html), [Species library](docs/species-library.html)
- **Scripting** — [SimulationAPI reference](docs/scripting-api.html), [Scripted scenarios](docs/scenario-setup.html), [Recording video](docs/video-recording.html)
- **Engine details** — [Architecture](docs/architecture.html), [Fish simulation](docs/simulation.html), [Rendering and streaming](docs/rendering.html), [Terrain generation](docs/terrain-generation.html)
- **Development** — [Building the application](docs/builds.html), [Editor tools](docs/editor-tools.html), [Contributing](docs/contributing.html)
- **About** — [License and credits](docs/about.html)


# Credits:
Oceanviz3 was developed by the Ecopath International Initiative, with contributions from Paweł Łyczkowski, Pietro di Chito, Mike Pan, and Jeroen Steenbeek.

OceanViz development acknowledges funding from projects MarinePlan (Improved transdisciplinary science for effective ecosystem-based maritime spatial planning and conservation in European Seas; European Union's Horizon Europe research and innovation programme HORIZON-CL6-2021-BIODIV-01-12 under grant agreement #101059407) and NECCTON (New Copernicus Capabilities for Trophic Ocean Networks; European Union's Research & Innovation Action under grant number #101081273)


# License:
OceanViz is released under the [European Union Public Licence (EUPL) 1.2](https://interoperable-europe.ec.europa.eu/collection/eupl/eupl-text-eupl-12). The licence text is in [LICENSE.txt](LICENSE.txt); see [License and credits](docs/about.html) for the full credits and third-party notices.

