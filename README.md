# Sendlix SMTP Relay

## Overview

The Sendlix SMTP Relay is a lightweight application that bridges your applications and the Sendlix email service. It accepts SMTP connections, authenticates clients, and forwards emails to the Sendlix API.

## Installation

### Prerequisites

- .NET 11 or later

### Steps

1. **Download**  
   Obtain the latest version of the Sendlix SMTP Relay.

2. **Extract**  
   Unpack the downloaded file into a directory of your choice.

3. **Configure**  
   Set up the relay using environment variables

## Configuration

The Sendlix SMTP Relay can be configured using environment variables. All settings are optional. Below are the available options:

- `ListenAddress`: The IP address the relay binds to (default: `127.0.0.1`).
- `Port`: The port the relay listens on (default: `587` and `465`).
- `ServerCertificatePath`: Path to an SSL certificate in PKCS12 format (optional).
- `ServerCertificatePassword`: Password for the SSL certificate (optional).
- `AuthorizedSenders:x`: List of user identifiers allowed to send emails through the relay (where `x` is a zero-based index).

### Example Configuration

```bash
ListenAddress=0.0.0.0
Port=587
AuthorizedSenders:0=YourUserIdentifier
```

## Usage

Run the application to start listening for SMTP connections on the configured address and port. Use any SMTP client to connect to the relay and send emails.

## Docker Support

You can also run the Sendlix SMTP Relay in a Docker container:

```bash
docker run -p 587:587 -p 465:465 ghcr.io/sendlix/smtp-relay/sendlix-smtp-relay:latest
```
