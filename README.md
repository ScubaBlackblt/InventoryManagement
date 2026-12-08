AI used to make README in markdown format, all content was made by human and output verified by human
# InventoryManagement

A local desktop application for managing personal inventory, components, files, and warranty information.

## Development Environment

**Platform:** Windows

### Required Software

| Software | Purpose | Required Components |
|---|---|---|
| Visual Studio Code | Local development | C# Dev Kit, .NET MAUI |
| Visual Studio | Building and packaging | .NET Multi-platform App UI Development, ASP.NET and Web Development, .NET Desktop Development |

### IDE Project Locations

| IDE | Open This Folder/File |
|---|---|
| Visual Studio Code | `InventoryManagment/MauiHybridApp1/` |
| Visual Studio | `InventoryManagement/MauiHybridApp1/MauiHybridApp1.csproj` |

---

## Build, Development, and Installation Guide

### 1. Switching Between Development and Installer Builds

The application supports two Windows configurations:

- **Development:** Runs the application directly without MSIX packaging.
- **Installer:** Packages the application as an installable MSIX package.

Switching between configurations requires changing the `WindowsPackageType` setting in the project file and the launch profile in `launchSettings.json`.

#### Development Configuration

Use this configuration when actively developing and testing the application.

**MauiHybridApp1.csproj**

```xml
<!-- Windows MSIX Packaging -->
<!-- <WindowsPackageType>MSIX</WindowsPackageType> -->

<!-- Local Debug -->
<WindowsPackageType>None</WindowsPackageType>
```

**Properties/launchSettings.json**

```json
{
  "profiles": {
    "Windows Machine": {
      "commandName": "Project",
      "nativeDebugging": false
    }
  }
}
```

**Purpose:**

- Runs the application directly through Visual Studio Code or Visual Studio.
- Supports normal debugging and breakpoints.
- Does not require installing an MSIX package.
- Useful for testing code changes during development.

#### Installer Configuration

Use this configuration when creating an installable version of the application or testing the packaged application.

**MauiHybridApp1.csproj**

```xml
<!-- Windows MSIX Packaging -->
<WindowsPackageType>MSIX</WindowsPackageType>

<!-- Local Debug -->
<!-- <WindowsPackageType>None</WindowsPackageType> -->
```

**Properties/launchSettings.json**

```json
{
  "profiles": {
    "Windows Machine": {
      "commandName": "MsixPackage",
      "nativeDebugging": false
    }
  }
}
```

---

### 2. Creating an Installer

To create an installer for distribution:

1. Switch the project to the **Installer Configuration** described above.
2. Open the solution in Visual Studio.
3. Select **Release** from the build configuration dropdown.
4. Right-click the `MauiHybridApp1` project in Solution Explorer.
5. Select **Publish**.
6. Choose the MSIX packaging option.
7. Complete the publishing process.

The publishing output should contain the MSIX package and its associated signing certificate. Depending on the publishing configuration, it may also include dependency files.

#### Signing Certificate

The MSIX package must be signed with a certificate trusted by the computer installing the application.

If you do not already have a signing certificate, you will need to create one.

To locate or create a certificate:

1. Right-click `MauiHybridApp1` in Visual Studio Solution Explorer.
2. Select **Properties**.
3. Navigate to the **Package** or **Packaging** section.
4. Find the **Signing** settings.
5. Select an existing certificate or create a new test certificate.

The certificate's publisher name must match the publisher specified in the application package. When using an existing certificate, make sure it matches the package publisher.

**Important:** The certificate is used to sign the MSIX package. The `.cer` file is the public certificate that must be distributed alongside the installer so other computers can trust the application.

When creating a certificate, you do not need to specify the Windows `Trusted People` certificate store. That store is selected later when installing the certificate on another computer.

#### Files Required for Distribution

| File | Purpose |
|---|---|
| `.msix` | Main application installer |
| `.cer` | Public signing certificate used to establish trust |

Make sure to provide both files to anyone installing the application.

---

### 3. Installing the Application on Another Computer

The application uses a signing certificate. Windows must trust this certificate before allowing the MSIX package to install.

#### Step 1: Transfer the Installation Files

Copy the following files to the computer where the application will be installed:

- The `.msix` installer.
- The `.cer` signing certificate.

#### Step 2: Install the Signing Certificate

1. Double-click the `.cer` certificate file.
2. Select **Install Certificate**.
3. Choose **Local Machine**.
4. Approve the administrator permission prompt if requested.
5. Select **Place all certificates in the following store**.
6. Click **Browse**.
7. Select **Trusted People**.
8. Click **OK** and finish the certificate installation.

#### Step 3: Install the Application

1. Double-click the `.msix` installer.
2. Windows App Installer should open.
3. Review the application information.
4. Click **Install**.
5. Wait for installation to complete.
6. Launch the application from the Windows Start Menu.

**Troubleshooting:** If Windows reports that a required framework is missing, install the corresponding dependency included with the publishing output or the required Windows App Runtime.

---

### 4. Running the Application Locally

To run the application in development mode:

1. Make sure `MauiHybridApp1.csproj` is configured for **Development Configuration**.
2. Make sure `Properties/launchSettings.json` matches the Development Configuration.
3. Open the project folder in Visual Studio Code.
4. Select the **Run and Debug** tab from the left sidebar.
5. Click **Run and Debug** to start the application.

#### Development Test Data

When running in development mode, test data is automatically generated.

- A test system named `TEST-Gaming PC` is added to the database.
- Deleting `TEST-Gaming PC` will cause the test data to be automatically generated again.

> **Development only:** This behavior is intended for testing and does not represent normal production data handling.
