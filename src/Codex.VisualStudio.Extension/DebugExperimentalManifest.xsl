<?xml version="1.0" encoding="utf-8"?>
<xsl:stylesheet version="1.0"
                xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                xmlns:vsix="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <xsl:output method="xml" encoding="utf-8" indent="yes" />

  <xsl:template match="@* | node()">
    <xsl:copy>
      <xsl:apply-templates select="@* | node()" />
    </xsl:copy>
  </xsl:template>

  <xsl:template match="vsix:Installation">
    <xsl:copy>
      <xsl:apply-templates select="@*[name() != 'Experimental']" />
      <xsl:attribute name="Experimental">true</xsl:attribute>
      <xsl:apply-templates select="node()" />
    </xsl:copy>
  </xsl:template>
</xsl:stylesheet>
