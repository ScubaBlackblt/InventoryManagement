# InventoryManagement
Packages/Software needed needed

Windows

Local Devlopment:
  VS Code
    C# Dev Kit Extension
    .Net MAUI

Deployment Maker:
  Visual Studio
    .NET Multi-Platform App UI Devlopment
    ASP.Net and Web devlopment
    .NET Desktop Devlopment


Location to point IDE
  VS Code:
    .../InventoryManagment/MauiHybridApp1/

  Visual Studio:
    ...InventoryManagement/MauiHybridApp1/MauiHybridApp1.csproj



MauiHybridApp1 – Build, Development, and Installation Guide

1. Switching Between Development and Installer Builds

The application has two configurations: Development and Installer. Switching between them requires changing the WindowsPackageType setting in the project file and the launch profile in launchSettings.json.

Development Configuration

Use this configuration when actively using the project through Visual Studio.

MauiHybridApp1.csproj

<!-- Windows MSIX Packaging -->
<!-- Make Windows package -->
<!-- <WindowsPackageType>MSIX</WindowsPackageType> -->

<!-- Local Debug -->
<WindowsPackageType>None</WindowsPackageType>

Properties/launchSettings.json

{
  "profiles": {
    "Windows Machine": {
      "commandName": "Project",
      "nativeDebugging": false
    }
  }
}

Purpose:

Runs the application directly through Visual Studio.

Allows normal debugging with breakpoints.

Does not require installing an MSIX package.

Useful for testing code changes during development.

Installer Configuration

Use this configuration when creating an installable version of the application or testing the packaged application.

MauiHybridApp1.csproj

<!-- Windows MSIX Packaging -->
<!-- Make Windows package -->
<WindowsPackageType>MSIX</WindowsPackageType>

<!-- Local Debug -->
<!-- <WindowsPackageType>None</WindowsPackageType> -->

Properties/launchSettings.json

{
  "profiles": {
    "Windows Machine": {
      "commandName": "MsixPackage",
      "nativeDebugging": false
    }
  }
}


2. Creating an Installer

To create an installer for distribution:

Switch the project to the Installer configuration described above.

Open the solution in Visual Studio.

Select Release from the build configuration dropdown.

Right-click the MauiHybridApp1 project in Solution Explorer.

Select Publish.

Choose the MSIX packaging option.

Complete the publishing process.

The publishing output should contain the MSIX package and its associated certificate. Depending on the publishing configuration, it may also include dependency files.

Files Required for Distribution

The following files should be provided to anyone installing the application:

File    Purpose
.msix   Main application installer
.cer    Public signing certificate


3. Installing the Application on Another Computer

Because the application uses a self-signed certificate, Windows must trust the certificate before allowing the MSIX package to install.

Step 1: Transfer the Installation Files

Copy the following files to the computer where the application will be installed:

The .msix installer.

The .cer certificate.


Step 2: Install the Signing Certificate

Double-click the .cer certificate file.

Select Install Certificate.

Choose Local Machine.

Approve the administrator permission prompt if requested.

Select Place all certificates in the following store.

Click Browse.

Select Trusted People.

Click OK and finish the certificate installation.

The certificate publisher must match the publisher specified in the application package.

Current application publisher:

CN=PFW_SoftwareEngi_Team

Step 3: Install the Application

Double-click the .msix installer.

Windows App Installer should open.

Review the application information.

Click Install.

Wait for installation to complete.

Launch the application from the Windows Start Menu.

If Windows reports that a required framework is missing, install the corresponding dependency included with the publishing output or the required Windows App Runtime.


4. Local Development Running
Make sure that 
Properties/launchSettings.json
and
MauiHybridApp1.csproj

Match the setting above and project is open in visual studio

On the left sidebar click the debug tab and click "Run and Debug"

Project will start

In this mode there is test data automatically generated.
Deleting the TEST-Gaming PC will cause the test data to be re added to database